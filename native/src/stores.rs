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

//! Optional backing stores and credentials supplied when creating an engine.

use std::collections::HashMap;
use std::sync::Arc;

use async_trait::async_trait;
use drasi_lib::builder::DrasiLibBuilder;
use drasi_lib::identity::{ApplicationIdentityProvider, Credentials, PasswordIdentityProvider};
use drasi_lib::secret_store::MemorySecretStoreProvider;
use drasi_lib::{StateStoreError, StateStoreProvider, StateStoreResult};
use serde::Deserialize;
use serde_json::Value;
use tokio::sync::RwLock;

use crate::error::{ErrorCode, FfiError, FfiResult};
use crate::wal::ReleasableWalProvider;

pub struct ReleasableStateStoreProvider {
    inner: RwLock<Option<Arc<dyn StateStoreProvider>>>,
}

impl ReleasableStateStoreProvider {
    pub fn new(provider: Arc<dyn StateStoreProvider>) -> Self {
        Self {
            inner: RwLock::new(Some(provider)),
        }
    }

    pub async fn release(&self) {
        self.inner.write().await.take();
    }
}

fn state_store_released() -> StateStoreError {
    StateStoreError::StorageError("State store provider has been released".to_string())
}

#[async_trait]
impl StateStoreProvider for ReleasableStateStoreProvider {
    async fn get(&self, store_id: &str, key: &str) -> StateStoreResult<Option<Vec<u8>>> {
        let guard = self.inner.read().await;
        guard.as_ref().ok_or_else(state_store_released)?.get(store_id, key).await
    }

    async fn set(&self, store_id: &str, key: &str, value: Vec<u8>) -> StateStoreResult<()> {
        let guard = self.inner.read().await;
        guard.as_ref().ok_or_else(state_store_released)?.set(store_id, key, value).await
    }

    async fn delete(&self, store_id: &str, key: &str) -> StateStoreResult<bool> {
        let guard = self.inner.read().await;
        guard.as_ref().ok_or_else(state_store_released)?.delete(store_id, key).await
    }

    async fn contains_key(&self, store_id: &str, key: &str) -> StateStoreResult<bool> {
        let guard = self.inner.read().await;
        guard.as_ref().ok_or_else(state_store_released)?.contains_key(store_id, key).await
    }

    async fn get_many(
        &self,
        store_id: &str,
        keys: &[&str],
    ) -> StateStoreResult<HashMap<String, Vec<u8>>> {
        let guard = self.inner.read().await;
        guard.as_ref().ok_or_else(state_store_released)?.get_many(store_id, keys).await
    }

    async fn set_many(&self, store_id: &str, entries: &[(&str, &[u8])]) -> StateStoreResult<()> {
        let guard = self.inner.read().await;
        guard.as_ref().ok_or_else(state_store_released)?.set_many(store_id, entries).await
    }

    async fn delete_many(&self, store_id: &str, keys: &[&str]) -> StateStoreResult<usize> {
        let guard = self.inner.read().await;
        guard.as_ref().ok_or_else(state_store_released)?.delete_many(store_id, keys).await
    }

    async fn clear_store(&self, store_id: &str) -> StateStoreResult<usize> {
        let guard = self.inner.read().await;
        guard.as_ref().ok_or_else(state_store_released)?.clear_store(store_id).await
    }

    async fn list_keys(&self, store_id: &str) -> StateStoreResult<Vec<String>> {
        let guard = self.inner.read().await;
        guard.as_ref().ok_or_else(state_store_released)?.list_keys(store_id).await
    }

    async fn store_exists(&self, store_id: &str) -> StateStoreResult<bool> {
        let guard = self.inner.read().await;
        guard.as_ref().ok_or_else(state_store_released)?.store_exists(store_id).await
    }

    async fn key_count(&self, store_id: &str) -> StateStoreResult<usize> {
        let guard = self.inner.read().await;
        guard.as_ref().ok_or_else(state_store_released)?.key_count(store_id).await
    }

    async fn sync(&self) -> StateStoreResult<()> {
        let guard = self.inner.read().await;
        guard.as_ref().ok_or_else(state_store_released)?.sync().await
    }

    fn is_durable(&self) -> bool {
        true
    }
}

#[derive(Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CreateOptions {
    #[serde(default)]
    pub secrets: HashMap<String, String>,
    #[serde(alias = "state_store")]
    pub state_store: Option<StateStoreJson>,
    #[serde(alias = "index_store")]
    pub index_store: Option<Value>,
    #[serde(alias = "wal_provider")]
    pub wal_provider: Option<WalProviderJson>,
    pub identity: Option<Value>,
    #[serde(alias = "plugins_dir")]
    pub plugins_dir: Option<String>,
}

#[derive(Deserialize)]
pub struct StateStoreJson {
    pub kind: String,
    pub path: Option<String>,
}

#[derive(Deserialize)]
pub struct WalProviderJson {
    pub kind: String,
    pub path: Option<String>,
}

pub enum Identity {
    Password { username: String, password: String },
    Token { username: String, token: String },
    Plugin { kind: String, config: Value },
}

impl CreateOptions {
    pub fn parse(json: Option<&str>) -> FfiResult<Self> {
        match json {
            None | Some("") => Ok(Self::default()),
            Some(raw) => serde_json::from_str(raw).map_err(|err| {
                FfiError::config(format!("create options are not valid JSON: {err}"))
            }),
        }
    }

    pub fn has_state_store(&self) -> bool {
        self.state_store.is_some()
    }

    pub fn identity_plugin(&self) -> FfiResult<Option<(String, Value)>> {
        Ok(match self.parse_identity()? {
            Some(Identity::Plugin { kind, config }) => Some((kind, config)),
            _ => None,
        })
    }

    pub fn parse_identity(&self) -> FfiResult<Option<Identity>> {
        let Some(value) = &self.identity else {
            return Ok(None);
        };
        let obj = value
            .as_object()
            .ok_or_else(|| FfiError::config("'identity' must be an object"))?;
        let kind = obj.get("kind").and_then(Value::as_str).ok_or_else(|| {
            FfiError::new(
                ErrorCode::IdentityKindRequired,
                "'identity' requires a 'kind'",
            )
        })?;
        Ok(Some(match kind {
            "password" => Identity::Password {
                username: required_str(obj, "username", ErrorCode::IdentityConfigInvalid)?,
                password: required_str(obj, "password", ErrorCode::IdentityConfigInvalid)?,
            },
            "token" => Identity::Token {
                username: obj
                    .get("username")
                    .and_then(Value::as_str)
                    .unwrap_or("")
                    .to_string(),
                token: required_str(obj, "token", ErrorCode::IdentityConfigInvalid)?,
            },
            other => {
                let mut config = value.clone();
                if let Some(map) = config.as_object_mut() {
                    map.remove("kind");
                }
                Identity::Plugin {
                    kind: other.to_string(),
                    config,
                }
            }
        }))
    }

    pub async fn apply(
        mut self,
        mut builder: DrasiLibBuilder,
        plugin_identity: Option<Arc<dyn drasi_lib::identity::IdentityProvider>>,
    ) -> FfiResult<(
        DrasiLibBuilder,
        HashMap<String, String>,
        Option<Arc<ReleasableStateStoreProvider>>,
        Option<Arc<ReleasableWalProvider>>,
    )> {
        let secrets = std::mem::take(&mut self.secrets);
        let mut state_store_handle = None;
        let mut wal_provider_handle = None;
        let mut store = MemorySecretStoreProvider::new();
        for (name, value) in &secrets {
            store = store.with_secret(name.clone(), value.clone());
        }
        builder = builder.with_secret_store_provider(Arc::new(store));

        if let Some(ref state_store) = self.state_store {
            if state_store.kind != "redb" {
                return Err(FfiError::new(
                    ErrorCode::UnknownStateStoreKind,
                    format!(
                        "unknown state store kind '{}', expected 'redb'",
                        state_store.kind
                    ),
                ));
            }
            let path = state_store.path.clone().ok_or_else(|| {
                FfiError::new(
                    ErrorCode::StateStorePathRequired,
                    "a redb state store requires a 'path'",
                )
            })?;
            let inner =
                drasi_state_store_redb::RedbStateStoreProvider::new(&path).map_err(|err| {
                    FfiError::new(
                        ErrorCode::ConfigInvalid,
                        format!("could not open the redb state store at '{path}': {err}"),
                    )
                })?;
            let provider = Arc::new(ReleasableStateStoreProvider::new(Arc::new(inner)));
            builder = builder.with_state_store_provider(provider.clone());
            state_store_handle = Some(provider);
        }

        if let Some(ref wal_provider) = self.wal_provider {
            if wal_provider.kind != "redb" {
                return Err(FfiError::new(
                    ErrorCode::UnknownWalProviderKind,
                    format!(
                        "unknown WAL provider kind '{}', expected 'redb'",
                        wal_provider.kind
                    ),
                ));
            }
            let path = wal_provider.path.clone().ok_or_else(|| {
                FfiError::new(
                    ErrorCode::WalProviderPathRequired,
                    "a redb WAL provider requires a 'path'",
                )
            })?;
            let provider = Arc::new(ReleasableWalProvider::new(Arc::new(
                drasi_wal_redb::RedbWalProvider::new(&path),
            )));
            builder = builder.with_wal_provider(provider.clone());
            wal_provider_handle = Some(provider);
        }

        let identity = self.parse_identity()?;
        if let Some(index_store) = self.index_store.take() {
            builder = apply_index_store(builder, index_store).await?;
        }

        if let Some(identity) = identity {
            let provider: Arc<dyn drasi_lib::identity::IdentityProvider> = match identity {
                Identity::Password { username, password } => {
                    Arc::new(PasswordIdentityProvider::new(username, password))
                }
                Identity::Token { username, token } => {
                    Arc::new(ApplicationIdentityProvider::new_sync(move |_| {
                        Ok(Credentials::Token {
                            username: username.clone(),
                            token: token.clone(),
                        })
                    }))
                }
                Identity::Plugin { kind, .. } => plugin_identity.ok_or_else(|| {
                    FfiError::new(
                        ErrorCode::UnknownIdentityKind,
                        format!(
                            "no identity plugin registered for kind '{kind}'; \
                             pass pluginsDir with the plugin in it"
                        ),
                    )
                })?,
            };
            builder = builder.with_identity_provider(provider);
        }

        Ok((builder, secrets, state_store_handle, wal_provider_handle))
    }
}

async fn apply_index_store(
    builder: DrasiLibBuilder,
    mut index_store: Value,
) -> FfiResult<DrasiLibBuilder> {
    use drasi_index_rocksdb::RocksDbIndexDescriptor;
    use drasi_plugin_sdk::descriptor::IndexBackendPluginDescriptor;

    let obj = index_store
        .as_object_mut()
        .ok_or_else(|| FfiError::config("'indexStore' must be an object"))?;
    let kind = obj
        .get("kind")
        .and_then(Value::as_str)
        .ok_or_else(|| {
            FfiError::new(
                ErrorCode::UnknownIndexStoreKind,
                "'indexStore' requires a 'kind'",
            )
        })?
        .to_string();
    if kind != "rocksdb" {
        return Err(FfiError::new(
            ErrorCode::UnknownIndexStoreKind,
            format!("unknown index store kind '{kind}', expected 'rocksdb'"),
        ));
    }
    if obj.get("path").and_then(Value::as_str).is_none() {
        return Err(FfiError::new(
            ErrorCode::IndexStorePathRequired,
            "a rocksdb index store requires a 'path'",
        ));
    }
    obj.remove("kind");
    rename(obj, "enable_archive", "enableArchive");
    rename(obj, "direct_io", "directIo");

    let provider = RocksDbIndexDescriptor
        .create_index_backend(&index_store)
        .await
        .map_err(|err| {
            FfiError::new(
                ErrorCode::ConfigInvalid,
                format!("could not open the RocksDB index store: {err}"),
            )
        })?;
    Ok(builder.with_default_index_provider("rocksdb", provider))
}

fn rename(fields: &mut serde_json::Map<String, Value>, from: &str, to: &str) {
    if let Some(value) = fields.remove(from) {
        fields.entry(to.to_string()).or_insert(value);
    }
}

fn required_str(
    obj: &serde_json::Map<String, Value>,
    key: &str,
    code: ErrorCode,
) -> FfiResult<String> {
    obj.get(key)
        .and_then(Value::as_str)
        .map(str::to_string)
        .ok_or_else(|| FfiError::new(code, format!("'{key}' is required")))
}
