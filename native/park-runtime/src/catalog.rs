use crate::{BrowserTransport, Error, Invocation, NativeHost, SourceRuntime};
mod install;
mod settings;
mod warm;
pub use install::{release, PluginPreview};
use park_net::{Sessions, Transport};
use serde::Deserialize;
use serde_json::Value;
use sha2::{Digest, Sha256};
use std::{
    collections::HashMap,
    fs,
    path::{Path, PathBuf},
    rc::Rc,
    sync::{Arc, Mutex, Weak},
    time::Duration,
};

#[derive(Deserialize)]
pub struct Installed {
    pub key: String,
    #[serde(default)]
    pub order: i64,
    #[serde(default)]
    pub sha256: String,
    #[serde(default, rename = "installGeneration")]
    pub install_generation: Option<String>,
    #[serde(default, rename = "categoryOverride")]
    pub category_override: Option<String>,
    pub enabled: Option<bool>,
}
#[derive(Deserialize)]
struct Registry {
    sources: Vec<Installed>,
}
pub struct SourceCatalog {
    root: PathBuf,
    polyfills: String,
    sessions: Arc<Sessions>,
    transport: Arc<Transport>,
    browser: Option<Arc<dyn BrowserTransport>>,
    writers: Mutex<HashMap<String, Weak<Mutex<()>>>>,
    manifests: Mutex<HashMap<(String, String), Value>>,
    warm: warm::WarmPool,
}
fn read_script(root: &Path, key: &str, digest: &str) -> Result<String, Error> {
    if !crate::source_key(key) {
        return Err(Error::Config);
    }
    if root
        .join(format!("source_install_{key}.json"))
        .try_exists()
        .map_err(|_| Error::Storage)?
    {
        return Err(Error::Storage);
    }
    let directory = root.join("sources");
    let path = directory.join(format!("{key}.js"));
    if fs::symlink_metadata(&directory)
        .map_err(|_| Error::Storage)?
        .file_type()
        .is_symlink()
        || !fs::symlink_metadata(&path)
            .map_err(|_| Error::Storage)?
            .is_file()
    {
        return Err(Error::Storage);
    }
    let raw = fs::read(&path).map_err(|_| Error::Storage)?;
    if !digest.is_empty() && !digest.eq_ignore_ascii_case(&format!("{:x}", Sha256::digest(&raw))) {
        return Err(Error::Config);
    }
    String::from_utf8(raw).map_err(|_| Error::Script)
}

pub fn installed_manifest(
    root: &Path,
    key: &str,
    digest: &str,
    polyfills: &str,
    call: Invocation,
) -> Result<Value, Error> {
    let script = read_script(root, key, digest)?;
    if let Some(manifest) = authorized_manifest(root, key, script.as_bytes())? {
        return Ok(manifest);
    }
    SourceRuntime::inspect(key, script.trim_start_matches('\u{feff}'), polyfills, call)
}

fn authorized_manifest(root: &Path, key: &str, script: &[u8]) -> Result<Option<Value>, Error> {
    let list = park_storage::plugins::registry(root).map_err(|_| Error::Storage)?;
    let digest = format!("{:x}", Sha256::digest(script));
    let entry = list["sources"].as_array().and_then(|rows| {
        rows.iter().find(|row| {
            row["key"] == key
                && row["sha256"]
                    .as_str()
                    .is_some_and(|hash| hash.eq_ignore_ascii_case(&digest))
        })
    });
    let Some(entry) = entry else {
        return Err(Error::Config);
    };
    match entry.get("authorizedManifest") {
        Some(manifest) if manifest.is_object() && manifest["key"] == key => {
            Ok(Some(manifest.clone()))
        }
        Some(_) => Err(Error::Config),
        // Bundled code is shipped with the application. Old downloaded
        // registrations must be reinstalled to record the reviewed declaration;
        // preserve their files and private state while refusing to widen access.
        None if entry["origin"] == "builtin" => Ok(None),
        None => Err(Error::Config),
    }
}
impl SourceCatalog {
    pub fn new(
        root: &Path,
        polyfills: String,
        sessions: Arc<Sessions>,
        transport: Arc<Transport>,
    ) -> Self {
        Self {
            root: root.to_owned(),
            polyfills,
            sessions,
            transport,
            browser: None,
            writers: Mutex::default(),
            manifests: Mutex::default(),
            warm: warm::WarmPool::default(),
        }
    }
    pub fn new_with_browser(
        root: &Path,
        polyfills: String,
        sessions: Arc<Sessions>,
        transport: Arc<Transport>,
        browser: Arc<dyn BrowserTransport>,
    ) -> Self {
        Self {
            root: root.to_owned(),
            polyfills,
            sessions,
            transport,
            browser: Some(browser),
            writers: Mutex::default(),
            manifests: Mutex::default(),
            warm: warm::WarmPool::default(),
        }
    }
    fn inspect_script_cached(
        &self,
        key: &str,
        script: &str,
        call: Invocation,
    ) -> Result<(Value, String), Error> {
        let trimmed = script.trim_start_matches('\u{feff}');
        let digest = format!("{:x}", Sha256::digest(trimmed.as_bytes()));
        if let Some(manifest) = authorized_manifest(&self.root, key, script.as_bytes())? {
            return Ok((manifest, digest));
        }
        let cache_key = (key.to_owned(), digest.clone());
        if let Ok(guard) = self.manifests.lock() {
            if let Some(cached) = guard.get(&cache_key) {
                return Ok((cached.clone(), digest));
            }
        }
        let manifest = SourceRuntime::inspect(key, trimmed, &self.polyfills, call)?;
        if let Ok(mut guard) = self.manifests.lock() {
            if guard.len() >= 256 {
                guard.clear();
            }
            guard.insert(cache_key, manifest.clone());
        }
        Ok((manifest, digest))
    }
    pub fn source_user_agent(&self, key: &str) -> Result<Option<String>, Error> {
        if !crate::source_key(key) {
            return Err(Error::Config);
        }
        let state = crate::SourceState::open(&self.root, key)?;
        Ok(state.snapshot()["settings"]["siteUserAgent"]
            .as_str()
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(str::to_owned))
    }
    fn registered(&self) -> Result<Vec<Installed>, Error> {
        let raw = match fs::read(self.root.join("sources.json")) {
            Ok(v) => v,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(Vec::new()),
            Err(_) => return Err(Error::Storage),
        };
        let mut entries: Registry = serde_json::from_slice(&raw).map_err(|_| Error::Storage)?;
        if entries.sources.iter().any(|s| !crate::source_key(&s.key)) {
            return Err(Error::Config);
        }
        entries.sources.sort_by_key(|s| s.order);
        Ok(entries.sources)
    }
    pub fn installed(&self) -> Result<Vec<Installed>, Error> {
        let mut entries = self.registered()?;
        entries.retain(|s| s.enabled != Some(false));
        Ok(entries)
    }
    pub fn management_manifest(&self, key: &str, call: Invocation) -> Result<Value, Error> {
        let _gate = self.lock(false, &call)?;
        let entry = self
            .registered()?
            .into_iter()
            .find(|s| s.key == key)
            .ok_or(Error::Config)?;
        let script = read_script(&self.root, key, &entry.sha256)?;
        let mut manifest = self.inspect_script_cached(key, &script, call)?.0;
        if let Some(category) = entry.category_override {
            manifest["category"] = Value::String(category);
        }
        Ok(manifest)
    }
    pub fn library_source_kinds(
        &self,
        keys: &[String],
        call: Invocation,
    ) -> Result<HashMap<String, String>, Error> {
        let _gate = self.lock(false, &call)?;
        let wanted: std::collections::HashSet<_> = keys.iter().collect();
        let mut kinds = HashMap::new();
        for entry in self
            .registered()?
            .into_iter()
            .filter(|entry| wanted.contains(&entry.key))
        {
            let script = read_script(&self.root, &entry.key, &entry.sha256)?;
            let (manifest, _) = self.inspect_script_cached(&entry.key, &script, call.clone())?;
            if let Some(kind) = manifest["type"].as_str() {
                kinds.insert(entry.key, kind.to_owned());
            }
        }
        Ok(kinds)
    }
    pub fn manifest(&self, key: &str, call: Invocation) -> Result<Value, Error> {
        let _gate = self.lock(false, &call)?;
        let source = self
            .installed()?
            .into_iter()
            .find(|s| s.key == key)
            .ok_or(Error::Config)?;
        let script = read_script(&self.root, key, &source.sha256)?;
        Ok(self.inspect_script_cached(key, &script, call)?.0)
    }
    pub fn manifest_with_digest(
        &self,
        key: &str,
        call: Invocation,
    ) -> Result<(Value, String), Error> {
        let _gate = self.lock(false, &call)?;
        let entry = self
            .installed()?
            .into_iter()
            .find(|r| r.key == key)
            .ok_or(Error::Config)?;
        let bytes = read_script(&self.root, key, &entry.sha256)?;
        self.inspect_script_cached(key, &bytes, call)
    }
    pub fn invoke(
        &self,
        key: &str,
        method: &str,
        args: &[Value],
        call: Invocation,
    ) -> Result<(Value, Value), Error> {
        self.invoke_installed(key, method, args, call, None)
    }

    /// 显式操作可以绑定到用户预览时的脚本，更新后的脚本需要重新展示操作。
    pub fn invoke_installed(
        &self,
        key: &str,
        method: &str,
        args: &[Value],
        call: Invocation,
        expected_digest: Option<&str>,
    ) -> Result<(Value, Value), Error> {
        let (manifest, response, _) =
            self.invoke_identified(key, method, args, call, expected_digest)?;
        Ok((manifest, response))
    }

    pub fn invoke_identified(
        &self,
        key: &str,
        method: &str,
        args: &[Value],
        call: Invocation,
        expected_digest: Option<&str>,
    ) -> Result<(Value, Value, String), Error> {
        self.run_method(key, method, args, call, expected_digest, None)
    }

    pub fn set_managed_account(
        &self,
        key: &str,
        enabled: bool,
        call: Invocation,
    ) -> Result<Value, Error> {
        let (_, result, _) =
            self.run_method(key, "account.enableManaged", &[], call, None, Some(enabled))?;
        Ok(result)
    }

    fn run_method(
        &self,
        key: &str,
        method: &str,
        args: &[Value],
        call: Invocation,
        expected_digest: Option<&str>,
        managed: Option<bool>,
    ) -> Result<(Value, Value, String), Error> {
        call.check()?;
        let _restore = self.lock(managed.is_some() || method == "account.logout", &call)?;
        if !crate::source_key(key) {
            return Err(Error::Config);
        }
        let gate = {
            let mut writers = self.writers.lock().map_err(|_| Error::Storage)?;
            writers.retain(|_, gate| gate.strong_count() > 0);
            if let Some(g) = writers.get(key).and_then(Weak::upgrade) {
                g
            } else {
                let g = Arc::new(Mutex::new(()));
                writers.insert(key.into(), Arc::downgrade(&g));
                g
            }
        };
        let _exclusive = loop {
            call.check()?;
            match gate.try_lock() {
                Ok(g) => break g,
                Err(std::sync::TryLockError::WouldBlock) => {
                    std::thread::sleep(Duration::from_millis(8))
                }
                Err(_) => return Err(Error::Storage),
            }
        };
        let source = self
            .installed()?
            .into_iter()
            .find(|s| s.key == key)
            .ok_or(Error::Config)?;
        let bytes = read_script(&self.root, key, &source.sha256)?;
        let (manifest, sha_digest) = self.inspect_script_cached(key, &bytes, call.clone())?;
        let digest = if source.sha256.is_empty() {
            sha_digest
        } else {
            source.sha256.clone()
        };
        if expected_digest.is_some_and(|expected| !expected.eq_ignore_ascii_case(&digest)) {
            return Err(Error::Config);
        }
        let script = bytes.trim_start_matches('\u{feff}');
        if method == "account.enableManaged" {
            let enabled = managed.ok_or(Error::Unsupported)?;
            if manifest["account"]["managedAccount"] != true {
                return Err(Error::Unsupported);
            }
            let mut state = crate::SourceState::open(&self.root, key)?;
            if enabled && !state.snapshot()["data"]["credentials"].is_null() {
                return Err(Error::Config);
            }
            state.set_option("managedAccount", enabled.into(), &call)?;
            self.warm.invalidate(key);
            if !enabled {
                return Ok((
                    manifest,
                    serde_json::json!({"ok":true,"value":null}),
                    digest,
                ));
            }
        }
        let domains = park_storage::cookies::declared_domains(&manifest);
        let generation = source
            .install_generation
            .clone()
            .or_else(|| Some(source.sha256.clone()));
        let spec = warm::WarmSpec {
            digest: digest.clone(),
            generation: generation.clone(),
            has_browser: self.browser.is_some(),
        };
        let open = warm::OpenSpec {
            root: self.root.clone(),
            key: key.to_owned(),
            domains,
            chat_domains: manifest["chat"]["domains"].clone(),
            confirmation: manifest["network"]["confirmation"].clone(),
            sessions: self.sessions.clone(),
            transport: self.transport.clone(),
            generation,
            browser: self.browser.clone(),
            polyfills: self.polyfills.clone(),
            script: script.to_owned(),
        };
        let require_account =
            manifest["account"]["required"] == true && !method.starts_with("account.");
        let result = self
            .warm
            .invoke(spec, &open, method, args, require_account, &call)?;
        if result["ok"] == true {
            let partition = || self.sessions.partition(key, park_net::Purpose::Source);
            match method {
                "account.logout" => {
                    partition()?.clear()?;
                    if manifest["account"]["managedAccount"] == true {
                        let mut state = crate::SourceState::open(&self.root, key)?;
                        if state.snapshot()["settings"]["managedAccount"] == true {
                            state.set_option("managedAccount", false.into(), &call)?;
                        }
                    }
                    self.warm.invalidate(key);
                }
                "account.enableManaged" | "account.login" => {
                    partition()?.invalidate()?;
                    self.warm.invalidate(key);
                }
                _ => {}
            }
        }
        Ok((manifest, result, digest))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reuses_warm_runtime_for_in_memory_session_and_invalidates_on_option_change() {
        // 切换选项会持久化站点状态，演示目录也需要配置设备密钥。
        park_storage::privacy::install(vec![7; 32]).unwrap();
        let dir = tempfile::tempdir().unwrap();
        let park_root = dir.path().join("park");
        fs::create_dir_all(park_root.join("sources")).unwrap();
        let script = r#"Park.register({
            key: 'warmtest', name: 'Warm Test', version: '0.0.1',
            homepage: 'https://example.com/', domains: ['example.com'],
            settings: [{ key: 'mode', label: 'Mode', type: 'text', default: 'a' }],
            feeds: [{ key: 'f', label: 'F' }],
            sessions: new Map(),
            async feed(_, req) {
                if (req && req.token) {
                    const hit = this.sessions.get(req.token);
                    if (!hit) throw Park.error('CONFIG', 'session lost');
                    return { items: [{ id: hit, title: hit }], page: 2, hasNext: false };
                }
                this.sessions.set('tok1', 'kept:' + (this.config.mode || 'none'));
                return { items: [{ id: '1', title: 'first' }], page: 1, hasNext: true, next: { token: 'tok1' } };
            }
        });"#;
        let digest = format!("{:x}", Sha256::digest(script.as_bytes()));
        fs::write(park_root.join("sources/warmtest.js"), script).unwrap();
        fs::write(
            park_root.join("sources.json"),
            serde_json::json!({"sources":[{"key":"warmtest","origin":"builtin","order":0,"enabled":true,"sha256":digest}]}).to_string(),
        )
        .unwrap();

        let polyfills = fs::read_to_string("../../clients/web/assets/runtime/polyfills.js")
            .expect("polyfills.js");
        let sessions = Arc::new(Sessions::new(&park_root));
        let transport = Arc::new(Transport::new(None, Transport::public_roots()).unwrap());
        let catalog = SourceCatalog::new(&park_root, polyfills, sessions, transport);
        let call = || Invocation::new(Duration::from_secs(10));

        let (_, r1) = catalog
            .invoke(
                "warmtest",
                "feed",
                &[serde_json::json!("f"), serde_json::json!({})],
                call(),
            )
            .unwrap();
        assert_eq!(r1["ok"], true, "feed1 failed: {r1}");

        let (_, r2) = catalog
            .invoke(
                "warmtest",
                "feed",
                &[serde_json::json!("f"), serde_json::json!({"token":"tok1"})],
                call(),
            )
            .unwrap();
        assert_eq!(r2["ok"], true, "warm feed2 failed: {r2}");
        assert_eq!(r2["value"]["items"][0]["id"], "kept:a");

        catalog
            .source_options(
                "warmtest",
                Some(("mode", Value::String("b".into()))),
                false,
                call(),
            )
            .unwrap();
        let (_, r3) = catalog
            .invoke(
                "warmtest",
                "feed",
                &[serde_json::json!("f"), serde_json::json!({"token":"tok1"})],
                call(),
            )
            .unwrap();
        assert_eq!(r3["ok"], false);
        assert_eq!(r3["error"]["code"], "CONFIG");

        let (_, r4) = catalog
            .invoke(
                "warmtest",
                "feed",
                &[serde_json::json!("f"), serde_json::json!({})],
                call(),
            )
            .unwrap();
        assert_eq!(r4["ok"], true);
        let (_, r5) = catalog
            .invoke(
                "warmtest",
                "feed",
                &[serde_json::json!("f"), serde_json::json!({"token":"tok1"})],
                call(),
            )
            .unwrap();
        assert_eq!(r5["value"]["items"][0]["id"], "kept:b");
    }
}
