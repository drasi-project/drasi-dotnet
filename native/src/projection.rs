// Copyright 2026 The Drasi Authors.
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

//! Static Cypher / GQL `RETURN` projection analyzer for host schema generation.

use std::collections::{HashMap, HashSet};

use drasi_query_ast::api::QueryConfiguration;
use drasi_query_ast::ast::{
    BinaryExpression, CaseExpression, Expression, FunctionExpression, Literal, MatchClause,
    ProjectionClause, Query, QueryPart, UnaryExpression,
};
use serde::Serialize;
use serde_json::Value;

use crate::error::{ErrorCode, FfiError, FfiResult};

struct DefaultQueryConfig;

impl QueryConfiguration for DefaultQueryConfig {
    fn get_aggregating_function_names(&self) -> HashSet<String> {
        [
            "count",
            "sum",
            "avg",
            "min",
            "max",
            "collect",
            "stdev",
            "stdevp",
            "percentileCont",
            "percentileDisc",
            "linearGradient",
        ]
        .into_iter()
        .flat_map(|name| [name.to_string(), name.to_ascii_uppercase()])
        .collect()
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ProjectedColumn {
    pub name: String,
    pub data_type: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ProjectionSchema {
    pub language: String,
    pub is_aggregation: bool,
    pub columns: Vec<ProjectedColumn>,
}

type SchemaLookup = HashMap<String, HashMap<String, String>>;

pub fn describe_query_json(
    language: Option<&str>,
    query: &str,
    graph_schema_json: Option<&str>,
) -> FfiResult<String> {
    let schema = describe_query(language, query, graph_schema_json)?;
    serde_json::to_string(&schema).map_err(FfiError::engine)
}

pub fn describe_query(
    language: Option<&str>,
    query: &str,
    graph_schema_json: Option<&str>,
) -> FfiResult<ProjectionSchema> {
    let lang = language
        .unwrap_or("cypher")
        .trim()
        .to_ascii_lowercase();
    let trimmed = query.trim();
    if trimmed.is_empty() {
        return Err(FfiError::config("query must not be empty"));
    }

    let config = DefaultQueryConfig;
    let ast: Query = match lang.as_str() {
        "cypher" => drasi_query_cypher::parse(trimmed, &config)
            .map_err(|err| FfiError::config(format!("invalid Cypher query: {err}")))?,
        "gql" => drasi_query_gql::parse(trimmed, &config)
            .map_err(|err| FfiError::config(format!("invalid GQL query: {err}")))?,
        other => {
            return Err(FfiError::new(
                ErrorCode::UnknownQueryLanguage,
                format!("unknown query language '{other}', expected 'cypher' or 'gql'"),
            ))
        }
    };

    let (node_props, rel_props) = parse_graph_schema_lookup(graph_schema_json)?;
    let var_bindings = collect_variable_labels(&ast);
    let mut alias_types: HashMap<String, String> = HashMap::new();

    for part in &ast.parts[..ast.parts.len().saturating_sub(1)] {
        for expr in projection_expressions(&part.return_clause) {
            let (col_name, inner) = extract_column_name_and_expr(expr, 0);
            let col_type = infer_type(inner, &var_bindings, &node_props, &rel_props, &alias_types);
            alias_types.insert(col_name, col_type);
        }
    }

    let Some(last_part) = ast.parts.last() else {
        return Ok(ProjectionSchema {
            language: lang,
            is_aggregation: false,
            columns: Vec::new(),
        });
    };

    let is_aggregation = matches!(last_part.return_clause, ProjectionClause::GroupBy { .. })
        || ast
            .parts
            .iter()
            .any(|p| matches!(p.return_clause, ProjectionClause::GroupBy { .. }));

    let columns = build_columns(
        last_part,
        &var_bindings,
        &node_props,
        &rel_props,
        &alias_types,
    );

    Ok(ProjectionSchema {
        language: lang,
        is_aggregation,
        columns,
    })
}

#[derive(Debug, Clone)]
enum VarKind {
    Node(Vec<String>),
    Relation(Vec<String>),
}

fn collect_variable_labels(ast: &Query) -> HashMap<String, VarKind> {
    let mut bindings = HashMap::new();
    for part in &ast.parts {
        for MatchClause { start, path, .. } in &part.match_clauses {
            if let Some(name) = &start.annotation.name {
                bindings.insert(
                    name.to_string(),
                    VarKind::Node(start.labels.iter().map(ToString::to_string).collect()),
                );
            }
            for (rel, node) in path {
                if let Some(name) = &rel.annotation.name {
                    bindings.insert(
                        name.to_string(),
                        VarKind::Relation(rel.labels.iter().map(ToString::to_string).collect()),
                    );
                }
                if let Some(name) = &node.annotation.name {
                    bindings.insert(
                        name.to_string(),
                        VarKind::Node(node.labels.iter().map(ToString::to_string).collect()),
                    );
                }
            }
        }
    }
    bindings
}

fn projection_expressions(clause: &ProjectionClause) -> Vec<&Expression> {
    match clause {
        ProjectionClause::Item(items) => items.iter().collect(),
        ProjectionClause::GroupBy {
            grouping,
            aggregates,
        } => grouping.iter().chain(aggregates.iter()).collect(),
    }
}

fn build_columns(
    part: &QueryPart,
    var_bindings: &HashMap<String, VarKind>,
    node_props: &SchemaLookup,
    rel_props: &SchemaLookup,
    alias_types: &HashMap<String, String>,
) -> Vec<ProjectedColumn> {
    projection_expressions(&part.return_clause)
        .into_iter()
        .enumerate()
        .map(|(index, expr)| {
            let (name, inner) = extract_column_name_and_expr(expr, index);
            let data_type = infer_type(inner, var_bindings, node_props, rel_props, alias_types);
            ProjectedColumn { name, data_type }
        })
        .collect()
}

fn extract_column_name_and_expr(expr: &Expression, index: usize) -> (String, &Expression) {
    match expr {
        Expression::UnaryExpression(UnaryExpression::Alias { source, alias }) => {
            (alias.to_string(), source.as_ref())
        }
        Expression::UnaryExpression(UnaryExpression::Property { name, key }) => {
            (format!("{name}.{key}"), expr)
        }
        Expression::UnaryExpression(UnaryExpression::ExpressionProperty { exp, key }) => {
            if let Expression::UnaryExpression(UnaryExpression::Identifier(ident)) = exp.as_ref() {
                (format!("{ident}.{key}"), expr)
            } else {
                (key.to_string(), expr)
            }
        }
        Expression::UnaryExpression(UnaryExpression::Identifier(ident)) => {
            (ident.to_string(), expr)
        }
        Expression::UnaryExpression(UnaryExpression::Parameter(param)) => {
            (format!("${param}"), expr)
        }
        Expression::FunctionExpression(func) => (func.name.to_string(), expr),
        _ => (format!("column_{index}"), expr),
    }
}

fn infer_type(
    expr: &Expression,
    var_bindings: &HashMap<String, VarKind>,
    node_props: &SchemaLookup,
    rel_props: &SchemaLookup,
    alias_types: &HashMap<String, String>,
) -> String {
    match expr {
        Expression::UnaryExpression(unary) => infer_unary_type(
            unary,
            var_bindings,
            node_props,
            rel_props,
            alias_types,
        ),
        Expression::BinaryExpression(bin) => {
            infer_binary_type(bin, var_bindings, node_props, rel_props, alias_types)
        }
        Expression::FunctionExpression(func) => infer_function_type(func),
        Expression::CaseExpression(case_expr) => {
            infer_case_type(case_expr, var_bindings, node_props, rel_props, alias_types)
        }
        Expression::ListExpression(_) | Expression::IteratorExpression(_) => "array".to_string(),
        Expression::ObjectExpression(_) => "object".to_string(),
    }
}

fn infer_unary_type(
    unary: &UnaryExpression,
    var_bindings: &HashMap<String, VarKind>,
    node_props: &SchemaLookup,
    rel_props: &SchemaLookup,
    alias_types: &HashMap<String, String>,
) -> String {
    match unary {
        UnaryExpression::Not(_)
        | UnaryExpression::Exists(_)
        | UnaryExpression::IsNull(_)
        | UnaryExpression::IsNotNull(_) => "boolean".to_string(),
        UnaryExpression::Literal(lit) => infer_literal_type(lit),
        UnaryExpression::Property { name, key } => {
            lookup_property_type(name.as_ref(), key.as_ref(), var_bindings, node_props, rel_props)
        }
        UnaryExpression::Identifier(ident) => {
            if let Some(known) = alias_types.get(ident.as_ref()) {
                known.clone()
            } else if var_bindings.contains_key(ident.as_ref()) {
                "object".to_string()
            } else {
                "any".to_string()
            }
        }
        UnaryExpression::Alias { source, .. } | UnaryExpression::Variable { value: source, .. } => {
            infer_type(source, var_bindings, node_props, rel_props, alias_types)
        }
        UnaryExpression::ExpressionProperty { exp, key } => {
            if let Expression::UnaryExpression(UnaryExpression::Identifier(ident)) = exp.as_ref() {
                lookup_property_type(ident.as_ref(), key.as_ref(), var_bindings, node_props, rel_props)
            } else {
                "any".to_string()
            }
        }
        UnaryExpression::ListRange { .. } => "array".to_string(),
        UnaryExpression::Parameter(_) => "any".to_string(),
    }
}

fn infer_literal_type(lit: &Literal) -> String {
    match lit {
        Literal::Integer(_) => "integer".to_string(),
        Literal::Real(_) => "number".to_string(),
        Literal::Boolean(_) => "boolean".to_string(),
        Literal::Text(_)
        | Literal::Date(_)
        | Literal::LocalTime(_)
        | Literal::ZonedTime(_)
        | Literal::LocalDateTime(_)
        | Literal::ZonedDateTime(_)
        | Literal::Duration(_) => "string".to_string(),
        Literal::Object(_) => "object".to_string(),
        Literal::Null | Literal::Expression(_) => "any".to_string(),
    }
}

fn infer_binary_type(
    bin: &BinaryExpression,
    var_bindings: &HashMap<String, VarKind>,
    node_props: &SchemaLookup,
    rel_props: &SchemaLookup,
    alias_types: &HashMap<String, String>,
) -> String {
    match bin {
        BinaryExpression::And(_, _)
        | BinaryExpression::Or(_, _)
        | BinaryExpression::Eq(_, _)
        | BinaryExpression::Ne(_, _)
        | BinaryExpression::Lt(_, _)
        | BinaryExpression::Le(_, _)
        | BinaryExpression::Gt(_, _)
        | BinaryExpression::Ge(_, _)
        | BinaryExpression::In(_, _)
        | BinaryExpression::HasLabel(_, _)
        | BinaryExpression::StartsWith(_, _)
        | BinaryExpression::EndsWith(_, _)
        | BinaryExpression::Contains(_, _) => "boolean".to_string(),
        BinaryExpression::Divide(_, _) | BinaryExpression::Exponent(_, _) => "number".to_string(),
        BinaryExpression::Add(a, b)
        | BinaryExpression::Subtract(a, b)
        | BinaryExpression::Multiply(a, b)
        | BinaryExpression::Modulo(a, b) => {
            let left = infer_type(a, var_bindings, node_props, rel_props, alias_types);
            let right = infer_type(b, var_bindings, node_props, rel_props, alias_types);
            if matches!(bin, BinaryExpression::Add(_, _))
                && (left == "string" || right == "string")
            {
                "string".to_string()
            } else if left == "integer" && right == "integer" {
                "integer".to_string()
            } else {
                "number".to_string()
            }
        }
        BinaryExpression::Index(_, _) => "any".to_string(),
    }
}

fn infer_function_type(func: &FunctionExpression) -> String {
    let lower = func.name.to_ascii_lowercase();
    match lower.as_str() {
        "count" | "size" | "length" | "tointeger" | "ceil" | "floor" | "round" | "sign" => {
            "integer".to_string()
        }
        "sum" | "avg" | "stdev" | "stdevp" | "percentilecont" | "percentiledisc" | "tofloat"
        | "abs" | "sqrt" | "rand" | "lineargradient" => "number".to_string(),
        "toboolean" | "isempty" => "boolean".to_string(),
        "collect" | "keys" | "labels" | "range" | "split" | "tail" | "reverse" => {
            "array".to_string()
        }
        "tostring" | "tolower" | "toupper" | "trim" | "ltrim" | "rtrim" | "replace"
        | "substring" | "left" | "right" | "id" | "elementid" | "type" => "string".to_string(),
        "properties" => "object".to_string(),
        _ => "any".to_string(),
    }
}

fn infer_case_type(
    case_expr: &CaseExpression,
    var_bindings: &HashMap<String, VarKind>,
    node_props: &SchemaLookup,
    rel_props: &SchemaLookup,
    alias_types: &HashMap<String, String>,
) -> String {
    let mut candidate: Option<String> = None;
    for (_, then_expr) in &case_expr.when {
        let inferred = infer_type(then_expr, var_bindings, node_props, rel_props, alias_types);
        if inferred != "any" {
            match &candidate {
                None => candidate = Some(inferred),
                Some(existing) if existing != &inferred => return "any".to_string(),
                _ => {}
            }
        }
    }
    if let Some(else_expr) = &case_expr.else_ {
        let inferred = infer_type(else_expr, var_bindings, node_props, rel_props, alias_types);
        if inferred != "any" {
            match &candidate {
                None => candidate = Some(inferred),
                Some(existing) if existing != &inferred => return "any".to_string(),
                _ => {}
            }
        }
    }
    candidate.unwrap_or_else(|| "any".to_string())
}

fn lookup_property_type(
    var_name: &str,
    prop_name: &str,
    var_bindings: &HashMap<String, VarKind>,
    node_props: &SchemaLookup,
    rel_props: &SchemaLookup,
) -> String {
    let Some(kind) = var_bindings.get(var_name) else {
        return "any".to_string();
    };
    let (labels, store) = match kind {
        VarKind::Node(labels) => (labels, node_props),
        VarKind::Relation(labels) => (labels, rel_props),
    };
    for label in labels {
        if let Some(props) = store.get(label) {
            if let Some(found) = props.get(prop_name) {
                return found.clone();
            }
        }
    }
    "any".to_string()
}

fn parse_graph_schema_lookup(
    graph_schema_json: Option<&str>,
) -> FfiResult<(SchemaLookup, SchemaLookup)> {
    let Some(raw) = graph_schema_json else {
        return Ok((HashMap::new(), HashMap::new()));
    };
    if raw.trim().is_empty() || raw.trim() == "null" {
        return Ok((HashMap::new(), HashMap::new()));
    }
    let root: Value = serde_json::from_str(raw)
        .map_err(|err| FfiError::config(format!("graph schema is not valid JSON: {err}")))?;
    let obj = root
        .as_object()
        .ok_or_else(|| FfiError::config("graph schema must be a JSON object"))?;
    let nodes = extract_label_map(obj.get("nodes"));
    let relations = extract_label_map(obj.get("relations"));
    Ok((nodes, relations))
}

fn extract_label_map(section: Option<&Value>) -> SchemaLookup {
    let mut result = HashMap::new();
    match section {
        Some(Value::Object(map)) => {
            for (label, entry) in map {
                result.insert(label.clone(), extract_properties(entry));
            }
        }
        Some(Value::Array(items)) => {
            for entry in items {
                if let Some(label) = entry.get("label").and_then(Value::as_str) {
                    result.insert(label.to_string(), extract_properties(entry));
                }
            }
        }
        _ => {}
    }
    result
}

fn extract_properties(entry: &Value) -> HashMap<String, String> {
    let mut props = HashMap::new();
    let Some(entry_obj) = entry.as_object() else {
        return props;
    };
    match entry_obj.get("properties") {
        Some(Value::Object(prop_map)) => {
            for (prop_name, prop_val) in prop_map {
                let raw_type = prop_val
                    .as_str()
                    .or_else(|| prop_val.get("type").and_then(Value::as_str))
                    .or_else(|| prop_val.get("dataType").and_then(Value::as_str))
                    .or_else(|| prop_val.get("data_type").and_then(Value::as_str))
                    .unwrap_or("any");
                props.insert(prop_name.clone(), normalize_schema_type(raw_type));
            }
        }
        Some(Value::Array(prop_list)) => {
            for item in prop_list {
                if let Some(name) = item.get("name").and_then(Value::as_str) {
                    let raw_type = item
                        .get("dataType")
                        .or_else(|| item.get("data_type"))
                        .or_else(|| item.get("type"))
                        .and_then(Value::as_str)
                        .unwrap_or("any");
                    props.insert(name.to_string(), normalize_schema_type(raw_type));
                }
            }
        }
        _ => {}
    }
    props
}

fn normalize_schema_type(raw: &str) -> String {
    match raw.trim().to_ascii_lowercase().as_str() {
        "int" | "int32" | "int64" | "integer" | "long" | "smallint" | "bigint" => {
            "integer".to_string()
        }
        "float" | "double" | "real" | "decimal" | "numeric" | "number" => "number".to_string(),
        "bool" | "boolean" => "boolean".to_string(),
        "str" | "string" | "text" | "varchar" | "uuid" | "date" | "datetime" | "timestamp" => {
            "string".to_string()
        }
        "array" | "list" => "array".to_string(),
        "object" | "map" | "json" | "jsonb" => "object".to_string(),
        _ => "any".to_string(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn cypher_aliases_and_graph_schema_types_resolve() {
        let schema_json = r#"{
            "nodes": {
                "Item": {
                    "properties": {
                        "id": { "type": "string" },
                        "quantity": { "dataType": "int64" },
                        "price": "double",
                        "active": { "data_type": "boolean" },
                        "tags": { "type": "array" },
                        "meta": { "type": "jsonb" },
                        "mystery": { "type": "custom_unknown" }
                    }
                }
            },
            "relations": [
                {
                    "label": "LINKED_TO",
                    "properties": [
                        { "name": "weight", "dataType": "float" }
                    ]
                }
            ]
        }"#;
        let query = "MATCH (i:Item)-[r:LINKED_TO]->(other:Item) \
                     RETURN i.id AS itemId, i.quantity AS qty, i.price * 2 AS doubled, \
                     i.active AS isActive, i.tags AS tags, i.meta AS meta, \
                     i.mystery AS mystery, r.weight AS relWeight, i.unlisted, i";
        let result = describe_query(Some("cypher"), query, Some(schema_json)).unwrap();
        assert_eq!(result.language, "cypher");
        assert!(!result.is_aggregation);
        let by_name: HashMap<_, _> = result
            .columns
            .iter()
            .map(|c| (c.name.as_str(), c.data_type.as_str()))
            .collect();
        assert_eq!(by_name["itemId"], "string");
        assert_eq!(by_name["qty"], "integer");
        assert_eq!(by_name["doubled"], "number");
        assert_eq!(by_name["isActive"], "boolean");
        assert_eq!(by_name["tags"], "array");
        assert_eq!(by_name["meta"], "object");
        assert_eq!(by_name["mystery"], "any");
        assert_eq!(by_name["relWeight"], "number");
        assert_eq!(by_name["i.unlisted"], "any");
        assert_eq!(by_name["i"], "object");
    }

    #[test]
    fn cypher_aggregation_functions_and_literals_infer_types() {
        let query = "MATCH (n:Record) \
                     RETURN n.category AS category, \
                            count(n) AS totalCount, \
                            sum(n.amount) AS totalAmount, \
                            collect(n.id) AS ids";
        let result = describe_query(None, query, None).unwrap();
        assert!(result.is_aggregation);
        assert_eq!(result.columns.len(), 4);
        assert_eq!(result.columns[0].name, "category");
        assert_eq!(result.columns[0].data_type, "any");
        assert_eq!(result.columns[1].name, "totalCount");
        assert_eq!(result.columns[1].data_type, "integer");
        assert_eq!(result.columns[2].name, "totalAmount");
        assert_eq!(result.columns[2].data_type, "number");
        assert_eq!(result.columns[3].name, "ids");
        assert_eq!(result.columns[3].data_type, "array");
    }

    #[test]
    fn expressions_literals_cases_and_with_chaining_work() {
        let query = "MATCH (n:Node) \
                     WITH n.code AS code, 1 + 2 AS three, 'prefix_' + 'x' AS labelText \
                     RETURN code, \
                            three, \
                            labelText, \
                            3.5 AS ratio, \
                            true AS flag, \
                            NOT false AS neg, \
                            10 / 2 AS divided, \
                            toUpper(code) AS upperCode, \
                            toBoolean('true') AS parsedBool, \
                            properties(n) AS propBag, \
                            coalesce(code, 'fallback') AS anyFunc, \
                            [1, 2] AS nums, \
                            { a: 1 } AS obj, \
                            CASE WHEN three > 1 THEN 'big' ELSE 'small' END AS bucket, \
                            CASE WHEN three > 1 THEN 1 ELSE 'mixed' END AS mixedCase";
        let json = describe_query_json(Some("Cypher"), query, Some("null")).unwrap();
        let parsed: Value = serde_json::from_str(&json).unwrap();
        assert_eq!(parsed["language"], "cypher");
        let cols = parsed["columns"].as_array().unwrap();
        let map: HashMap<_, _> = cols
            .iter()
            .map(|c| (c["name"].as_str().unwrap(), c["dataType"].as_str().unwrap()))
            .collect();
        assert_eq!(map["code"], "any");
        assert_eq!(map["three"], "integer");
        assert_eq!(map["labelText"], "string");
        assert_eq!(map["ratio"], "number");
        assert_eq!(map["flag"], "boolean");
        assert_eq!(map["neg"], "boolean");
        assert_eq!(map["divided"], "number");
        assert_eq!(map["upperCode"], "string");
        assert_eq!(map["parsedBool"], "boolean");
        assert_eq!(map["propBag"], "object");
        assert_eq!(map["anyFunc"], "any");
        assert_eq!(map["nums"], "array");
        assert_eq!(map["obj"], "object");
        assert_eq!(map["bucket"], "string");
        assert_eq!(map["mixedCase"], "any");
    }

    #[test]
    fn gql_queries_and_errors_are_handled() {
        let gql = "MATCH (x:Entity) WHERE x.score > 10 RETURN x.id AS entityId, x.score > 20 AS high";
        let res = describe_query(Some("gql"), gql, Some("")).unwrap();
        assert_eq!(res.language, "gql");
        assert_eq!(res.columns.len(), 2);
        assert_eq!(res.columns[0].name, "entityId");
        assert_eq!(res.columns[1].name, "high");
        assert_eq!(res.columns[1].data_type, "boolean");

        let bad_lang = describe_query(Some("sql"), gql, None).unwrap_err();
        assert_eq!(bad_lang.code, ErrorCode::UnknownQueryLanguage);

        let empty = describe_query(Some("cypher"), "   ", None).unwrap_err();
        assert_eq!(empty.code, ErrorCode::ConfigInvalid);

        let bad_syntax = describe_query(Some("cypher"), "NOT A QUERY", None).unwrap_err();
        assert_eq!(bad_syntax.code, ErrorCode::ConfigInvalid);

        let bad_gql = describe_query(Some("gql"), "NOT A QUERY", None).unwrap_err();
        assert_eq!(bad_gql.code, ErrorCode::ConfigInvalid);

        let bad_schema = describe_query(Some("cypher"), gql, Some("{bad")).unwrap_err();
        assert_eq!(bad_schema.code, ErrorCode::ConfigInvalid);

        let arr_schema = describe_query(Some("cypher"), gql, Some("[]")).unwrap_err();
        assert_eq!(arr_schema.code, ErrorCode::ConfigInvalid);
    }

    #[test]
    fn unaliased_functions_parameters_and_nested_properties_extract_names() {
        let query = "MATCH (n:Entity) RETURN count(n), $param, properties(n).nested, 1 + 1, NULL AS emptyVal";
        let res = describe_query(Some("cypher"), query, None).unwrap();
        let names: HashSet<_> = res.columns.iter().map(|c| c.name.as_str()).collect();
        assert!(names.contains("count"));
        assert!(names.contains("$param"));
        assert!(names.contains("nested"));
        assert!(names.contains("column_2"));
        assert!(names.contains("emptyVal"));
    }
}
