mod crypto;
mod store;

use std::fs;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use tauri::{Emitter, Manager, State};

pub struct AppState {
    data_dir: PathBuf,
    db: Mutex<rusqlite::Connection>,
    identity: Mutex<Option<String>>,
    events: Mutex<Option<tauri::async_runtime::JoinHandle<()>>>,
    /// 本次会话已解锁的条目密钥（进程退出即消失）
    item_keys: Mutex<std::collections::HashMap<String, [u8; 32]>>,
    /// 会话令牌只保存在 Rust 进程内存中，不落 WebView localStorage
    tokens: Mutex<Option<SessionTokens>>,
    /// 进行中的附件上传取消标记（按 blobId）
    uploads: Mutex<std::collections::HashMap<String, Arc<AtomicBool>>>,
    /// 流式播放的媒体流注册表（随机 streamId -> 解密信息）
    media_streams: Mutex<std::collections::HashMap<String, MediaStream>>,
    /// 关闭窗口时隐藏到托盘而不是退出（桌面端）
    close_to_tray: Mutex<bool>,
}

#[derive(Clone)]
struct MediaStream {
    org_id: String,
    blob_id: String,
    mime: String,
    chunked: bool,
    keys: Vec<String>,
}

#[derive(serde::Serialize, Clone)]
#[serde(rename_all = "camelCase")]
struct UploadProgress {
    blob_id: String,
    stage: String,
    progress: f64,
}

#[derive(Clone)]
struct SessionTokens {
    server: String,
    access: String,
    refresh: String,
}

/// 只给同一服务端地址附带访问令牌，避免令牌被发往其它主机。
fn auth_token_for_url(tokens: &Option<SessionTokens>, url: &str) -> Option<String> {
    let t = tokens.as_ref()?;
    let base = t.server.trim_end_matches('/');
    if url == base || url.starts_with(&format!("{base}/")) {
        Some(t.access.clone())
    } else {
        None
    }
}

#[derive(serde::Serialize, serde::Deserialize, Clone)]
struct IdentityProfile {
    account_id: String,
    identity: String,
    /// 最近一次登录使用的服务端地址，切换账号时一并恢复
    #[serde(default)]
    server: String,
}

#[derive(serde::Serialize, serde::Deserialize, Default, Clone)]
struct IdentityProfiles {
    #[serde(default)]
    active: String,
    #[serde(default)]
    profiles: Vec<IdentityProfile>,
}

fn load_profiles_from(dir: &std::path::Path) -> IdentityProfiles {
    fs::read_to_string(dir.join("identities.json"))
        .ok()
        .and_then(|text| serde_json::from_str(&text).ok())
        .unwrap_or_default()
}

fn account_db_path(dir: &std::path::Path, account_id: &str) -> PathBuf {
    dir.join(format!("yunji-{account_id}.db"))
}

impl AppState {
    fn profiles_path(&self) -> PathBuf {
        self.data_dir.join("identities.json")
    }

    fn load_profiles(&self) -> IdentityProfiles {
        load_profiles_from(&self.data_dir)
    }

    fn save_profiles(&self, profiles: &IdentityProfiles) -> Result<(), String> {
        let text = serde_json::to_string_pretty(profiles).map_err(|e| e.to_string())?;
        let path = self.profiles_path();
        fs::write(&path, text).map_err(|e| format!("写入账号列表失败: {e}"))?;
        restrict_file(&path);
        Ok(())
    }

    /// 指向某个账号的本地库；首次从旧的单库 yunji.db 迁移。
    fn switch_db(&self, account_id: Option<&str>) -> Result<(), String> {
        let guest = self.data_dir.join("yunji.db");
        let path = match account_id {
            Some(id) => account_db_path(&self.data_dir, id),
            None => guest.clone(),
        };

        let mut guard = self.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
        // 先释放旧连接，避免 SQLite 文件在打开状态下被移动
        *guard = rusqlite::Connection::open_in_memory().map_err(|e| e.to_string())?;

        if account_id.is_some() && !path.exists() && guest.exists() {
            let _ = fs::rename(&guest, &path);
            for suffix in ["-wal", "-shm"] {
                let from = self.data_dir.join(format!("yunji.db{suffix}"));
                let to = self.data_dir.join(format!("yunji-{}.db{suffix}", account_id.unwrap()));
                if from.exists() {
                    let _ = fs::rename(from, to);
                }
            }
        }

        *guard = store::open(&path).map_err(|e| format!("打开本地库失败: {e}"))?;
        Ok(())
    }

    /// 记录当前账号最近使用的服务端。
    fn set_active_server(&self, server: &str) -> Result<(), String> {
        let mut profiles = self.load_profiles();
        if profiles.active.is_empty() {
            return Ok(());
        }
        let active = profiles.active.clone();
        let Some(profile) = profiles.profiles.iter_mut().find(|p| p.account_id == active) else {
            return Ok(());
        };
        profile.server = server.to_string();
        self.save_profiles(&profiles)
    }

    /// 记住身份（写入账号列表、设为当前、切换到对应本地库）。
    fn remember_identity(&self, identity: &str) -> Result<crypto::IdentityInfo, String> {
        let seed = crypto::decode_identity(identity)?;
        let keys = crypto::derive(seed)?;
        let normalized = crypto::encode_identity(&seed);
        let account_id = keys.account_id();

        let mut profiles = self.load_profiles();
        let existing_server = profiles
            .profiles
            .iter()
            .find(|p| p.account_id == account_id)
            .map(|p| p.server.clone())
            .unwrap_or_default();
        profiles.profiles.retain(|p| p.account_id != account_id);
        profiles.profiles.push(IdentityProfile {
            account_id: account_id.clone(),
            identity: normalized.clone(),
            server: existing_server,
        });
        profiles.active = account_id.clone();
        self.save_profiles(&profiles)?;

        write_identity_file(&self.identity_path(), &normalized)?;
        *self.identity.lock().map_err(|_| "身份状态锁损坏".to_string())? = Some(normalized.clone());
        self.switch_db(Some(&account_id))?;

        Ok(crypto::identity_info(&keys, normalized))
    }

    fn identity_string(&self) -> Result<String, String> {
        self.identity
            .lock()
            .map_err(|_| "身份状态锁损坏".to_string())?
            .clone()
            .ok_or_else(|| "尚未创建身份".to_string())
    }

    fn keys(&self) -> Result<crypto::Keys, String> {
        let identity = self.identity_string()?;
        crypto::derive(crypto::decode_identity(&identity)?)
    }

    fn identity_path(&self) -> PathBuf {
        self.data_dir.join("identity.key")
    }
}

#[cfg(unix)]
fn restrict_file(path: &std::path::Path) {
    use std::os::unix::fs::PermissionsExt;
    let _ = fs::set_permissions(path, fs::Permissions::from_mode(0o600));
}

#[cfg(not(unix))]
fn restrict_file(_path: &std::path::Path) {}

fn write_identity_file(path: &PathBuf, identity: &str) -> Result<(), String> {
    fs::write(path, identity).map_err(|e| format!("写入身份文件失败: {e}"))?;
    restrict_file(path);
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        let _ = fs::set_permissions(path, fs::Permissions::from_mode(0o600));
    }
    Ok(())
}

// ------------------------------------------------------------- identity

#[tauri::command]
fn identity_create(state: State<'_, AppState>) -> Result<crypto::IdentityInfo, String> {
    let (_keys, identity) = crypto::generate_identity()?;
    state.remember_identity(&identity)
}

/// 只生成、不落盘：用于「轮换身份」时先拿到新身份与新公钥。
#[tauri::command]
fn identity_generate() -> Result<crypto::IdentityInfo, String> {
    let (keys, identity) = crypto::generate_identity()?;
    Ok(crypto::identity_info(&keys, identity))
}

/// 用指定身份串的 Ed25519 私钥签名任意消息（轮换身份需要新身份签名证明）。
#[tauri::command]
fn sign_message(identity: String, message: String) -> Result<String, String> {
    use ed25519_dalek::Signer;
    let seed = crypto::decode_identity(&identity)?;
    let keys = crypto::derive(seed)?;
    let signing = ed25519_dalek::SigningKey::from_bytes(&keys.sign_seed);
    Ok(crypto::b64_encode(&signing.sign(message.as_bytes()).to_bytes()))
}

#[tauri::command]
fn identity_import(identity: String, state: State<'_, AppState>) -> Result<crypto::IdentityInfo, String> {
    state.remember_identity(&identity)
}

#[tauri::command]
fn identity_profiles(state: State<'_, AppState>) -> Result<serde_json::Value, String> {
    let profiles = state.load_profiles();
    Ok(serde_json::json!({
        "active": profiles.active,
        "profiles": profiles.profiles.iter().map(|p| serde_json::json!({
            "account_id": p.account_id,
            "server": p.server,
            "active": p.account_id == profiles.active,
        })).collect::<Vec<_>>(),
    }))
}

#[tauri::command]
fn account_activate(account_id: String, state: State<'_, AppState>) -> Result<serde_json::Value, String> {
    let profiles = state.load_profiles();
    let entry = profiles
        .profiles
        .iter()
        .find(|p| p.account_id == account_id)
        .ok_or_else(|| "本机没有这个账号".to_string())?
        .clone();
    state.remember_identity(&entry.identity)?;
    Ok(serde_json::json!({ "server": entry.server }))
}

/// 记录当前账号最近使用的服务端，切换账号时恢复，避免把账号登录到错误的服务器。
#[tauri::command]
fn account_set_server(server: String, state: State<'_, AppState>) -> Result<(), String> {
    state.set_active_server(&server)
}

#[tauri::command]
fn account_forget(account_id: String, state: State<'_, AppState>) -> Result<(), String> {
    let mut profiles = state.load_profiles();
    if profiles.active == account_id {
        return Err("请先切换到其他账号，再移除当前账号".into());
    }
    profiles.profiles.retain(|p| p.account_id != account_id);
    state.save_profiles(&profiles)?;

    let base = account_db_path(&state.data_dir, &account_id);
    let _ = fs::remove_file(&base);
    let _ = fs::remove_file(base.with_file_name(format!("{}-wal", base.file_name().unwrap().to_string_lossy())));
    let _ = fs::remove_file(base.with_file_name(format!("{}-shm", base.file_name().unwrap().to_string_lossy())));
    Ok(())
}

/// 注销账号后清理本机数据：清空库、移除当前身份与账号列表。
#[tauri::command]
fn local_wipe(state: State<'_, AppState>) -> Result<(), String> {
    {
        let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
        conn.execute_batch("DELETE FROM items; DELETE FROM orgs; DELETE FROM meta;")
            .map_err(|e| e.to_string())?;
        let _ = conn.execute_batch("VACUUM;");
    }
    if let Ok(mut keys) = state.item_keys.lock() {
        keys.clear();
    }

    let profiles = state.load_profiles();
    let account_id = state
        .identity
        .lock()
        .map_err(|_| "身份状态锁损坏".to_string())?
        .clone()
        .and_then(|identity| crypto::decode_identity(&identity).ok())
        .and_then(|seed| crypto::derive(seed).ok())
        .map(|keys| keys.account_id())
        .or_else(|| if profiles.active.is_empty() { None } else { Some(profiles.active.clone()) });

    if let Some(account_id) = account_id {
        let mut remaining = profiles.clone();
        remaining.profiles.retain(|p| p.account_id != account_id);
        remaining.active = String::new();
        state.save_profiles(&remaining)?;
        let base = account_db_path(&state.data_dir, &account_id);
        let _ = fs::remove_file(&base);
        for suffix in ["-wal", "-shm"] {
            let side = base.with_file_name(format!(
                "{}{}",
                base.file_name().map(|n| n.to_string_lossy().to_string()).unwrap_or_default(),
                suffix
            ));
            let _ = fs::remove_file(side);
        }
    }

    let _ = fs::remove_file(state.identity_path());
    *state.identity.lock().map_err(|_| "身份状态锁损坏".to_string())? = None;
    state.switch_db(None)?;
    Ok(())
}

#[tauri::command]
fn identity_current(state: State<'_, AppState>) -> Result<Option<crypto::IdentityInfo>, String> {
    let guard = state.identity.lock().map_err(|_| "身份状态锁损坏".to_string())?;
    match guard.as_ref() {
        None => Ok(None),
        Some(text) => {
            let keys = crypto::derive(crypto::decode_identity(text)?)?;
            Ok(Some(crypto::identity_info(&keys, text.clone())))
        }
    }
}

#[tauri::command]
fn identity_logout(state: State<'_, AppState>) -> Result<(), String> {
    if let Ok(mut keys) = state.item_keys.lock() {
        keys.clear();
    }
    let _ = fs::remove_file(state.identity_path());
    *state.identity.lock().map_err(|_| "身份状态锁损坏".to_string())? = None;

    // 退出登录：清掉当前账号，但保留账号列表与各自的本地库，方便之后切回
    let mut profiles = state.load_profiles();
    profiles.active = String::new();
    state.save_profiles(&profiles)?;
    state.switch_db(None)?;
    Ok(())
}

#[tauri::command]
fn sign_auth(challenge_id: String, nonce: String, state: State<'_, AppState>) -> Result<String, String> {
    Ok(crypto::sign_auth(&state.keys()?, &challenge_id, &nonce))
}

/// 为更新账号 X25519 公钥签名（服务端防止他人篡改成员加密公钥）。
#[tauri::command]
fn sign_enc_key(enc_public_key: String, state: State<'_, AppState>) -> Result<String, String> {
    use ed25519_dalek::Signer;
    let keys = state.keys()?;
    let message = format!(
        "yunji-enc-key-v1\n{}\n{}",
        keys.account_id(),
        enc_public_key.trim()
    );
    let signing = ed25519_dalek::SigningKey::from_bytes(&keys.sign_seed);
    Ok(crypto::b64_encode(&signing.sign(message.as_bytes()).to_bytes()))
}

// ------------------------------------------------------------- storage

/// 本地字段加密：payload 落盘前用身份派生的 vault key 密封。
fn seal_payload(state: &AppState, payload: &str) -> Result<String, String> {
    let keys = state.keys()?;
    let sealed = crypto::seal_local(&keys.vault_key, payload.as_bytes())?;
    Ok(format!("v1:{sealed}"))
}

/// 读取时解密；兼容早期明文行（无 v1: 前缀）。
fn open_payload(state: &AppState, payload: &str) -> String {
    let Some(rest) = payload.strip_prefix("v1:") else {
        return payload.to_string();
    };
    match state.keys() {
        Ok(keys) => match crypto::open_local(&keys.vault_key, rest) {
            Ok(bytes) => String::from_utf8_lossy(&bytes).to_string(),
            Err(_) => String::new(),
        },
        Err(_) => String::new(),
    }
}

fn decrypt_row(state: &AppState, mut row: store::ItemRow) -> store::ItemRow {
    if row.locked {
        let key = state
            .item_keys
            .lock()
            .ok()
            .and_then(|keys| keys.get(&row.item_id).copied());
        match key {
            Some(key) => {
                row.payload = crypto::open_locked(&key, &row.item_id, &row.item_type, &row.payload)
                    .map(|bytes| String::from_utf8_lossy(&bytes).to_string())
                    .unwrap_or_default();
                row.base_payload = if row.base_payload.is_empty() {
                    String::new()
                } else {
                    crypto::open_locked(&key, &row.item_id, &row.item_type, &row.base_payload)
                        .map(|bytes| String::from_utf8_lossy(&bytes).to_string())
                        .unwrap_or_default()
                };
            }
            None => {
                // 未解锁：不向界面暴露任何内容
                row.payload = String::new();
                row.base_payload = String::new();
            }
        }
        return row;
    }

    row.payload = open_payload(state, &row.payload);
    // 同步基线同样属于明文内容，落盘时必须与 payload 使用同一套本地加密；
    // 这里兼容旧版本留下的明文 base_payload（open_payload 原样返回）。
    row.base_payload = open_payload(state, &row.base_payload);
    row
}

fn decrypt_rows(state: &AppState, rows: Vec<store::ItemRow>) -> Vec<store::ItemRow> {
    rows.into_iter().map(|row| decrypt_row(state, row)).collect()
}

#[tauri::command]
fn org_list(server: String, state: State<'_, AppState>) -> Result<Vec<store::OrgRow>, String> {
    let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
    store::list_orgs(&conn, &server).map_err(|e| e.to_string())
}

#[tauri::command]
fn org_bind_legacy(server: String, state: State<'_, AppState>) -> Result<(), String> {
    let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
    store::bind_legacy_orgs(&conn, &server).map(|_| ()).map_err(|e| e.to_string())
}

#[tauri::command]
fn org_save(org: store::OrgRow, state: State<'_, AppState>) -> Result<(), String> {
    let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
    store::upsert_org(&conn, &org).map_err(|e| e.to_string())
}

#[tauri::command]
fn org_remove(org_id: String, state: State<'_, AppState>) -> Result<(), String> {
    let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
    store::remove_org(&conn, &org_id).map_err(|e| e.to_string())
}

#[tauri::command]
fn item_list(org_id: String, state: State<'_, AppState>) -> Result<Vec<store::ItemRow>, String> {
    let rows = {
        let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
        store::list_items(&conn, &org_id).map_err(|e| e.to_string())?
    };
    Ok(decrypt_rows(&state, rows))
}

#[tauri::command]
fn item_list_deleted(org_id: String, state: State<'_, AppState>) -> Result<Vec<store::ItemRow>, String> {
    let rows = {
        let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
        store::list_deleted(&conn, &org_id).map_err(|e| e.to_string())?
    };
    Ok(decrypt_rows(&state, rows))
}

#[tauri::command]
fn item_purge(item_id: String, state: State<'_, AppState>) -> Result<(), String> {
    let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
    store::purge(&conn, &item_id).map_err(|e| e.to_string())
}

#[tauri::command]
fn trash_empty(org_id: String, state: State<'_, AppState>) -> Result<usize, String> {
    let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
    store::purge_all_deleted(&conn, &org_id).map_err(|e| e.to_string())
}

#[tauri::command]
fn item_list_dirty(org_id: String, state: State<'_, AppState>) -> Result<Vec<store::ItemRow>, String> {
    let rows = {
        let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
        store::list_dirty(&conn, &org_id).map_err(|e| e.to_string())?
    };
    Ok(decrypt_rows(&state, rows))
}

#[tauri::command]
fn item_get(item_id: String, state: State<'_, AppState>) -> Result<Option<store::ItemRow>, String> {
    let row = {
        let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
        store::get_item(&conn, &item_id).map_err(|e| e.to_string())?
    };
    Ok(row.map(|r| decrypt_row(&state, r)))
}

#[tauri::command]
fn item_save(mut item: store::ItemRow, state: State<'_, AppState>) -> Result<(), String> {
    let existing = {
        let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
        store::get_item(&conn, &item.item_id).map_err(|e| e.to_string())?
    };

    if let Some(old) = existing {
        if old.locked {
            let key = state
                .item_keys
                .lock()
                .map_err(|_| "锁定缓存损坏".to_string())?
                .get(&item.item_id)
                .copied()
                .ok_or_else(|| "条目已锁定，请先解锁".to_string())?;

            item.locked = true;
            item.lock_wrap = old.lock_wrap;
            item.payload = crypto::seal_locked(&key, &item.item_id, item.payload.as_bytes())?;
            item.base_payload = if item.base_payload.is_empty() {
                String::new()
            } else {
                crypto::seal_locked(&key, &item.item_id, item.base_payload.as_bytes())?
            };

            let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
            return store::save_item(&conn, &item).map_err(|e| e.to_string());
        }
    }

    item.payload = seal_payload(&state, &item.payload)?;
    if !item.base_payload.is_empty() {
        item.base_payload = seal_payload(&state, &item.base_payload)?;
    }
    let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
    store::save_item(&conn, &item).map_err(|e| e.to_string())
}

// -------------------------------------------------------------- item lock

#[derive(serde::Serialize)]
pub struct UnlockedItem {
    pub payload: String,
    pub base_payload: String,
}

#[tauri::command]
fn item_lock(item_id: String, password: String, state: State<'_, AppState>) -> Result<(), String> {
    if password.trim().len() < 6 {
        return Err("密码至少 6 位".into());
    }

    let (row, plaintext, base_plain) = {
        let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
        let row = store::get_item(&conn, &item_id).map_err(|e| e.to_string())?.ok_or("条目不存在")?;
        if row.locked {
            return Err("条目已经是锁定状态".into());
        }
        let plaintext = open_payload(&state, &row.payload);
        let base_plain = if row.base_payload.is_empty() {
            String::new()
        } else {
            open_payload(&state, &row.base_payload)
        };
        (row, plaintext, base_plain)
    };
    let _ = row;

    let (wrap, key) = crypto::lock_wrap(&password, &item_id)?;
    let sealed = crypto::seal_locked(&key, &item_id, plaintext.as_bytes())?;
    let sealed_base = if base_plain.is_empty() {
        String::new()
    } else {
        crypto::seal_locked(&key, &item_id, base_plain.as_bytes())?
    };

    {
        let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
        store::set_locked(
            &conn,
            &item_id,
            true,
            &crypto::b64_encode(&wrap),
            &sealed,
            &sealed_base,
            Some(true),
        )
        .map_err(|e| e.to_string())?;
    }
    state
        .item_keys
        .lock()
        .map_err(|_| "锁定缓存损坏".to_string())?
        .insert(item_id, key);
    Ok(())
}

#[tauri::command]
fn item_unlock(item_id: String, password: String, state: State<'_, AppState>) -> Result<UnlockedItem, String> {
    let row = {
        let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
        store::get_item(&conn, &item_id).map_err(|e| e.to_string())?.ok_or("条目不存在")?
    };

    if !row.locked {
        let payload = open_payload(&state, &row.payload);
        let base_payload = if row.base_payload.is_empty() {
            String::new()
        } else {
            open_payload(&state, &row.base_payload)
        };
        return Ok(UnlockedItem { payload, base_payload });
    }

    let wrap = crypto::b64_decode(&row.lock_wrap)?;
    let key = crypto::unlock_wrap(&password, &item_id, &wrap)?;
    let plain = crypto::open_locked(&key, &item_id, &row.item_type, &row.payload)?;
    let base = if row.base_payload.is_empty() {
        Vec::new()
    } else {
        crypto::open_locked(&key, &item_id, &row.item_type, &row.base_payload)?
    };

    // 把 r2（远端密文）转成本地 p2 格式
    let sealed = crypto::seal_locked(&key, &item_id, &plain)?;
    let sealed_base = if base.is_empty() {
        String::new()
    } else {
        crypto::seal_locked(&key, &item_id, &base)?
    };
    {
        let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
        store::set_locked(&conn, &item_id, true, &row.lock_wrap, &sealed, &sealed_base, None)
            .map_err(|e| e.to_string())?;
    }
    state
        .item_keys
        .lock()
        .map_err(|_| "锁定缓存损坏".to_string())?
        .insert(item_id, key);

    Ok(UnlockedItem {
        payload: String::from_utf8_lossy(&plain).to_string(),
        base_payload: String::from_utf8_lossy(&base).to_string(),
    })
}

#[tauri::command]
fn item_change_password(
    item_id: String,
    old_password: String,
    new_password: String,
    state: State<'_, AppState>,
) -> Result<(), String> {
    if new_password.trim().len() < 6 {
        return Err("新密码至少 6 位".into());
    }
    let row = {
        let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
        store::get_item(&conn, &item_id).map_err(|e| e.to_string())?.ok_or("条目不存在")?
    };
    if !row.locked {
        return Err("条目未锁定".into());
    }

    let wrap = crypto::b64_decode(&row.lock_wrap)?;
    let key = crypto::unlock_wrap(&old_password, &item_id, &wrap)?;
    let new_wrap = crypto::rewrap_item_key(&new_password, &item_id, &key)?;

    {
        let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
        store::set_locked(
            &conn,
            &item_id,
            true,
            &crypto::b64_encode(&new_wrap),
            &row.payload,
            &row.base_payload,
            Some(true),
        )
        .map_err(|e| e.to_string())?;
    }
    state
        .item_keys
        .lock()
        .map_err(|_| "锁定缓存损坏".to_string())?
        .insert(item_id, key);
    Ok(())
}

#[tauri::command]
fn item_remove_password(item_id: String, password: String, state: State<'_, AppState>) -> Result<(), String> {
    let row = {
        let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
        store::get_item(&conn, &item_id).map_err(|e| e.to_string())?.ok_or("条目不存在")?
    };
    if !row.locked {
        return Err("条目未锁定".into());
    }

    let wrap = crypto::b64_decode(&row.lock_wrap)?;
    let key = crypto::unlock_wrap(&password, &item_id, &wrap)?;
    let plain = crypto::open_locked(&key, &item_id, &row.item_type, &row.payload)?;
    let base = if row.base_payload.is_empty() {
        Vec::new()
    } else {
        crypto::open_locked(&key, &item_id, &row.item_type, &row.base_payload)?
    };

    let payload_text = String::from_utf8_lossy(&plain).to_string();
    let base_text = String::from_utf8_lossy(&base).to_string();
    let sealed = seal_payload(&state, &payload_text)?;
    let sealed_base = if base_text.is_empty() {
        String::new()
    } else {
        seal_payload(&state, &base_text)?
    };

    {
        let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
        store::set_locked(&conn, &item_id, false, "", &sealed, &sealed_base, Some(true))
            .map_err(|e| e.to_string())?;
    }
    state
        .item_keys
        .lock()
        .map_err(|_| "锁定缓存损坏".to_string())?
        .remove(&item_id);
    Ok(())
}

#[tauri::command]
fn item_adopt_locked(
    item_id: String,
    org_id: String,
    item_type: String,
    scope: String,
    wrapped_key: String,
    nonce: String,
    ciphertext: String,
    rev: i64,
    updated_at: String,
    state: State<'_, AppState>,
) -> Result<(), String> {
    let wrap = crypto::b64_decode(&wrapped_key)?;
    if !crypto::is_locked_wrap(&wrap) {
        return Err("不是密码锁定的条目".into());
    }

    let row = store::ItemRow {
        item_id,
        org_id,
        item_type,
        payload: String::new(),
        scope,
        base_payload: String::new(),
        locked: true,
        lock_wrap: crypto::b64_encode(&wrap),
        rev,
        dirty: false,
        deleted: false,
        updated_at,
    };

    let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
    store::adopt_locked(&conn, &row, &row.lock_wrap, &nonce, &ciphertext).map_err(|e| e.to_string())
}

/// 推送时使用：锁定条目复用本地 item_key 与密码包裹，普通条目走 OMK。
#[tauri::command]
fn seal_item_for_sync(
    item_id: String,
    item_type: String,
    scope: String,
    omk: String,
    payload: String,
    state: State<'_, AppState>,
) -> Result<crypto::SealedItem, String> {
    let row = {
        let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
        store::get_item(&conn, &item_id).map_err(|e| e.to_string())?.ok_or("条目不存在")?
    };

    if row.locked {
        let key = state
            .item_keys
            .lock()
            .map_err(|_| "锁定缓存损坏".to_string())?
            .get(&item_id)
            .copied()
            .ok_or_else(|| "条目已锁定，请先解锁再同步".to_string())?;
        let (nonce, ciphertext) = crypto::seal_with_key(&key, &item_id, &item_type, payload.as_bytes())?;
        return Ok(crypto::SealedItem {
            wrapped_key: row.lock_wrap,
            nonce,
            ciphertext,
        });
    }

    let root = item_root_key(&state, &scope, &omk)?;
    crypto::seal_item(&root, &item_id, &item_type, payload.as_bytes())
}

#[tauri::command]
fn item_delete(item_id: String, state: State<'_, AppState>) -> Result<(), String> {
    let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
    store::delete_local(&conn, &item_id).map_err(|e| e.to_string())
}

#[tauri::command]
fn item_mark_synced(item_id: String, rev: i64, updated_at: String, state: State<'_, AppState>) -> Result<(), String> {
    let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
    store::mark_synced(&conn, &item_id, rev, &updated_at).map_err(|e| e.to_string())
}

#[tauri::command]
fn cursor_set(org_id: String, cursor: i64, state: State<'_, AppState>) -> Result<(), String> {
    let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
    store::set_cursor(&conn, &org_id, cursor).map_err(|e| e.to_string())
}

// ------------------------------------------------------------- crypto

#[tauri::command]
fn seal_to_self(plaintext: String, aad: String, state: State<'_, AppState>) -> Result<String, String> {
    let keys = state.keys()?;
    let raw = crypto::b64_decode(&plaintext)?;
    let blob = crypto::seal_to(&keys.enc_public, &raw, aad.as_bytes())?;
    Ok(crypto::b64_encode(&blob))
}

#[tauri::command]
fn open_from_self(blob: String, aad: String, state: State<'_, AppState>) -> Result<String, String> {
    let keys = state.keys()?;
    let raw = crypto::b64_decode(&blob)?;
    let plaintext = crypto::open_from(&keys.enc_secret, &raw, aad.as_bytes())?;
    Ok(crypto::b64_encode(&plaintext))
}

#[tauri::command]
fn seal_audit(scope: String, omk: String, item_id: String, data: String, state: State<'_, AppState>) -> Result<String, String> {
    let root = item_root_key(&state, &scope, &omk)?;
    let plain = crypto::b64_decode(&data)?;
    Ok(crypto::b64_encode(&crypto::seal_audit(&root, &item_id, &plain)?))
}

#[tauri::command]
fn open_audit(scope: String, omk: String, item_id: String, data: String, state: State<'_, AppState>) -> Result<String, String> {
    let root = item_root_key(&state, &scope, &omk)?;
    let sealed = crypto::b64_decode(&data)?;
    let plain = crypto::open_audit(&root, &item_id, &sealed)?;
    Ok(crypto::b64_encode(&plain))
}

/// 把明文密封给指定 X25519 公钥（用于分发轮换后的组织密钥）。
#[tauri::command]
fn seal_to_public(pk: String, plaintext: String, aad: String) -> Result<String, String> {
    let raw_pk = crypto::b64_decode(&pk)?;
    let raw = crypto::b64_decode(&plaintext)?;
    let blob = crypto::seal_to(&raw_pk, &raw, aad.as_bytes())?;
    Ok(crypto::b64_encode(&blob))
}

#[tauri::command]
fn cursor_reset(org_id: String, state: State<'_, AppState>) -> Result<(), String> {
    let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
    store::reset_cursor(&conn, &org_id).map_err(|e| e.to_string())
}

/// 审计链校验用：对规范化文本做 SHA-256，返回小写十六进制。
#[tauri::command]
fn sha256_hex(text: String) -> String {
    use sha2::{Digest, Sha256};
    let mut hasher = Sha256::new();
    hasher.update(text.as_bytes());
    hex_encode(&hasher.finalize())
}

fn hex_encode(bytes: &[u8]) -> String {
    const HEX: &[u8; 16] = b"0123456789abcdef";
    let mut out = String::with_capacity(bytes.len() * 2);
    for b in bytes {
        out.push(HEX[(b >> 4) as usize] as char);
        out.push(HEX[(b & 0x0f) as usize] as char);
    }
    out
}

#[tauri::command]
fn seal_comment(scope: String, omk: String, item_id: String, data: String, state: State<'_, AppState>) -> Result<String, String> {
    let root = item_root_key(&state, &scope, &omk)?;
    let plain = crypto::b64_decode(&data)?;
    Ok(crypto::b64_encode(&crypto::seal_comment(&root, &item_id, &plain)?))
}

#[tauri::command]
fn open_comment(scope: String, omk: String, item_id: String, data: String, state: State<'_, AppState>) -> Result<String, String> {
    let root = item_root_key(&state, &scope, &omk)?;
    let sealed = crypto::b64_decode(&data)?;
    let plain = crypto::open_comment(&root, &item_id, &sealed)?;
    Ok(crypto::b64_encode(&plain))
}

#[tauri::command]
fn set_close_to_tray(enabled: bool, state: State<'_, AppState>) -> Result<(), String> {
    *state.close_to_tray.lock().map_err(|_| "设置锁损坏".to_string())? = enabled;
    Ok(())
}

#[tauri::command]
fn get_close_to_tray(state: State<'_, AppState>) -> Result<bool, String> {
    Ok(*state.close_to_tray.lock().map_err(|_| "设置锁损坏".to_string())?)
}

fn show_main_window<R: tauri::Runtime>(app: &tauri::AppHandle<R>) {
    if let Some(window) = app.get_webview_window("main") {
        let _ = window.show();
        #[cfg(desktop)]
        let _ = window.unminimize();
        let _ = window.set_focus();
    }
}

#[tauri::command]
fn new_omk() -> String {
    crypto::random_key_b64()
}

/// scope=private 时用身份派生的个人密钥，其他成员无法解密。
fn item_root_key(state: &AppState, scope: &str, omk: &str) -> Result<String, String> {
    if scope == "private" {
        Ok(crypto::b64_encode(&state.keys()?.personal_key))
    } else {
        Ok(omk.to_string())
    }
}

#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
struct EnvelopeRecipient {
    account_id: String,
    enc_public_key: String,
}

#[tauri::command]
fn seal_item_envelopes(
    item_id: String,
    item_type: String,
    payload: String,
    recipients: Vec<EnvelopeRecipient>,
) -> Result<crypto::SealedItem, String> {
    let mut parsed = Vec::with_capacity(recipients.len());
    for recipient in recipients {
        let pk = crypto::b64_decode(&recipient.enc_public_key)?;
        parsed.push((recipient.account_id, pk));
    }
    crypto::seal_item_envelopes(&item_id, &item_type, payload.as_bytes(), &parsed)
}

#[tauri::command]
fn open_item_envelopes(
    item_id: String,
    item_type: String,
    wrapped_key: String,
    nonce: String,
    ciphertext: String,
    state: State<'_, AppState>,
) -> Result<String, String> {
    let keys = state.keys()?;
    crypto::open_item_envelopes(
        &keys.enc_secret,
        &keys.account_id(),
        &item_id,
        &item_type,
        &wrapped_key,
        &nonce,
        &ciphertext,
    )
}

#[tauri::command]
fn seal_item(
    scope: String,
    omk: String,
    item_id: String,
    item_type: String,
    payload: String,
    state: State<'_, AppState>,
) -> Result<crypto::SealedItem, String> {
    let root = item_root_key(&state, &scope, &omk)?;
    crypto::seal_item(&root, &item_id, &item_type, payload.as_bytes())
}

#[tauri::command]
fn open_item(
    scope: String,
    omk: String,
    item_id: String,
    item_type: String,
    wrapped_key: String,
    nonce: String,
    ciphertext: String,
    state: State<'_, AppState>,
) -> Result<String, String> {
    let root = item_root_key(&state, &scope, &omk)?;
    crypto::open_item(&root, &item_id, &item_type, &wrapped_key, &nonce, &ciphertext)
}

#[tauri::command]
fn invite_create(
    org_id: String,
    omk: String,
    invite_id: String,
    key_version: u32,
    expires_at: i64,
) -> Result<crypto::InviteInfo, String> {
    crypto::create_invite(&org_id, &omk, &invite_id, key_version, expires_at)
}

#[tauri::command]
fn invite_parse(invite: String) -> Result<crypto::InviteInfo, String> {
    crypto::parse_invite(&invite)
}

#[cfg_attr(mobile, tauri::mobile_entry_point)]
pub fn run() {
    #[allow(unused_mut)]
    let mut builder = tauri::Builder::default();

    // 单例插件必须最先注册：重复启动时只唤醒已有窗口，然后第二个进程自行退出。
    #[cfg(desktop)]
    {
        builder = builder.plugin(tauri_plugin_single_instance::init(|app, _argv, _cwd| {
            show_main_window(app);
        }));
    }

    builder = builder.register_asynchronous_uri_scheme_protocol(
        "yunji-media",
        |ctx, request, responder| {
            let app = ctx.app_handle().clone();
            tauri::async_runtime::spawn(async move {
                let response = serve_media_request(app, request).await;
                responder.respond(response);
            });
        },
    );

    builder = builder
        .plugin(tauri_plugin_dialog::init())
        .plugin(tauri_plugin_notification::init())
        .plugin(tauri_plugin_opener::init());

    #[cfg(mobile)]
    {
        builder = builder.plugin(tauri_plugin_barcode_scanner::init());
    }

    builder
        .setup(|app| {
            if cfg!(debug_assertions) {
                app.handle().plugin(
                    tauri_plugin_log::Builder::default()
                        .level(log::LevelFilter::Info)
                        .build(),
                )?;
            }

            let data_dir = app.path().app_data_dir()?;
            fs::create_dir_all(&data_dir)?;
            #[cfg(unix)]
            {
                use std::os::unix::fs::PermissionsExt;
                let _ = fs::set_permissions(&data_dir, fs::Permissions::from_mode(0o700));
            }
            let conn = store::open(&data_dir.join("yunji.db"))?;
            let mut identity = fs::read_to_string(data_dir.join("identity.key"))
                .ok()
                .map(|s| s.trim().to_string())
                .filter(|s| !s.is_empty());

            // identity.key 丢失时回退到账号列表里记录的当前身份
            if identity.is_none() {
                let profiles = load_profiles_from(&data_dir);
                if !profiles.active.is_empty() {
                    identity = profiles
                        .profiles
                        .iter()
                        .find(|p| p.account_id == profiles.active)
                        .map(|p| p.identity.clone());
                }
            }

            let state = AppState {
                data_dir,
                db: Mutex::new(conn),
                identity: Mutex::new(identity.clone()),
                events: Mutex::new(None),
                item_keys: Mutex::new(std::collections::HashMap::new()),
                tokens: Mutex::new(None),
                uploads: Mutex::new(std::collections::HashMap::new()),
                media_streams: Mutex::new(std::collections::HashMap::new()),
                close_to_tray: Mutex::new(true),
            };

            // 有身份时切换到该账号的独立本地库（旧的 yunji.db 会自动迁移）
            if let Some(identity) = identity {
                let _ = state.remember_identity(&identity);
            }
            app.manage(state);

            #[cfg(desktop)]
            {
                use tauri::menu::{Menu, MenuItem};
                use tauri::tray::{MouseButton, MouseButtonState, TrayIconBuilder, TrayIconEvent};

                let show_item = MenuItem::with_id(app, "show", "打开云记", true, None::<&str>)?;
                let quit_item = MenuItem::with_id(app, "quit", "退出", true, None::<&str>)?;
                let menu = Menu::with_items(app, &[&show_item, &quit_item])?;

                let mut tray = TrayIconBuilder::with_id("yunji-tray")
                    .tooltip("云记")
                    .menu(&menu)
                    .show_menu_on_left_click(false)
                    .on_menu_event(|app, event| match event.id.as_ref() {
                        "show" => show_main_window(app),
                        "quit" => app.exit(0),
                        _ => {}
                    })
                    .on_tray_icon_event(|tray, event| {
                        if let TrayIconEvent::Click {
                            button: MouseButton::Left,
                            button_state: MouseButtonState::Up,
                            ..
                        } = event
                        {
                            show_main_window(tray.app_handle());
                        }
                    });
                if let Some(icon) = app.default_window_icon() {
                    tray = tray.icon(icon.clone());
                }
                tray.build(app)?;
            }
            Ok(())
        })
        .on_window_event(|window, event| {
            #[cfg(desktop)]
            if let tauri::WindowEvent::CloseRequested { api, .. } = event {
                let state = window.state::<AppState>();
                let hide = state.close_to_tray.lock().map(|v| *v).unwrap_or(false);
                if hide {
                    api.prevent_close();
                    let _ = window.hide();
                }
            }
        })
        .invoke_handler(tauri::generate_handler![
            set_close_to_tray,
            get_close_to_tray,
            identity_create,
            identity_generate,
            identity_profiles,
            account_activate,
            account_set_server,
            account_forget,
            local_wipe,
            sign_message,
            sign_enc_key,
            identity_import,
            identity_current,
            identity_logout,
            sign_auth,
            org_list,
            org_bind_legacy,
            org_save,
            org_remove,
            item_list,
            item_list_dirty,
            item_list_deleted,
            item_purge,
            trash_empty,
            write_bundle,
            archive_seal,
            archive_open,
            backup_seal,
            backup_open,
            item_get,
            item_save,
            item_delete,
            item_mark_synced,
            cursor_set,
            new_omk,
            sha256_hex,
            seal_to_public,
            cursor_reset,
            seal_audit,
            open_audit,
            seal_comment,
            open_comment,
            item_lock,
            item_unlock,
            item_change_password,
            item_remove_password,
            item_adopt_locked,
            seal_item_for_sync,
            seal_item_envelopes,
            open_item_envelopes,
            seal_to_self,
            open_from_self,
            seal_item,
            open_item,
            invite_create,
            invite_parse,
            tokens_set,
            tokens_clear,
            tokens_refresh,
            http_request,
            seal_blob,
            open_blob,
            seal_private_blob,
            open_private_blob,
            open_chunked_blob,
            open_private_chunked_blob,
            seal_chunked_blob,
            seal_private_chunked_blob,
            register_attachment_stream,
            upload_attachment_file,
            cancel_attachment_upload,
            read_file,
            save_file,
            http_binary,
            start_events,
            stop_events,
        ])
        .run(tauri::generate_context!())
        .expect("error while running tauri application");
}

// --------------------------------------------------------------- http client

#[derive(serde::Serialize)]
pub struct HttpResponse {
    pub status: u16,
    pub body: String,
}

#[tauri::command]
fn tokens_set(server: String, access: String, refresh: String, state: State<'_, AppState>) -> Result<(), String> {
    *state.tokens.lock().map_err(|_| "令牌锁损坏".to_string())? = Some(SessionTokens {
        server: server.trim_end_matches('/').to_string(),
        access,
        refresh,
    });
    Ok(())
}

#[tauri::command]
fn tokens_clear(state: State<'_, AppState>) -> Result<(), String> {
    *state.tokens.lock().map_err(|_| "令牌锁损坏".to_string())? = None;
    Ok(())
}

/// 用 Rust 侧保存的 refresh token 刷新访问令牌，令牌不经页面脚本。
#[tauri::command]
async fn tokens_refresh(state: State<'_, AppState>) -> Result<bool, String> {
    let (server, refresh) = {
        let guard = state.tokens.lock().map_err(|_| "令牌锁损坏".to_string())?;
        match guard.as_ref() {
            Some(t) => (t.server.clone(), t.refresh.clone()),
            None => return Ok(false),
        }
    };

    let client = reqwest::Client::builder()
        .timeout(std::time::Duration::from_secs(30))
        .build()
        .map_err(|e| format!("创建 HTTP 客户端失败: {e}"))?;
    let res = client
        .post(format!("{server}/v1/auth/refresh"))
        .json(&serde_json::json!({ "refreshToken": refresh }))
        .send()
        .await
        .map_err(|e| format!("刷新令牌失败: {e}"))?;
    if !res.status().is_success() {
        return Ok(false);
    }
    let text = res.text().await.map_err(|e| format!("读取刷新响应失败: {e}"))?;
    let parsed: serde_json::Value =
        serde_json::from_str(&text).map_err(|e| format!("解析刷新响应失败: {e}"))?;
    let access = parsed
        .get("accessToken")
        .and_then(|v| v.as_str())
        .ok_or("刷新响应缺少 accessToken")?
        .to_string();
    let new_refresh = parsed
        .get("refreshToken")
        .and_then(|v| v.as_str())
        .ok_or("刷新响应缺少 refreshToken")?
        .to_string();

    let mut guard = state.tokens.lock().map_err(|_| "令牌锁损坏".to_string())?;
    if let Some(t) = guard.as_mut() {
        t.access = access;
        t.refresh = new_refresh;
    }
    Ok(true)
}

/// 所有网络请求经由 Rust 发出：绕开 WebView 的混合内容/CORS 限制，
/// 访问令牌由 Rust 注入到请求头，页面脚本拿不到可持久化的令牌。
#[tauri::command]
async fn http_request(
    method: String,
    url: String,
    body: Option<String>,
    headers: std::collections::HashMap<String, String>,
    use_auth: Option<bool>,
    state: State<'_, AppState>,
) -> Result<HttpResponse, String> {
    let client = reqwest::Client::builder()
        .timeout(std::time::Duration::from_secs(60))
        .build()
        .map_err(|e| format!("创建 HTTP 客户端失败: {e}"))?;

    let parsed = reqwest::Method::from_bytes(method.as_bytes())
        .map_err(|_| format!("非法 HTTP 方法: {method}"))?;

    let auth_header = if use_auth.unwrap_or(false) {
        let guard = state.tokens.lock().map_err(|_| "令牌锁损坏".to_string())?;
        auth_token_for_url(&guard, &url).map(|token| format!("Bearer {token}"))
    } else {
        None
    };

    let mut request = client.request(parsed, &url);
    for (key, value) in headers {
        request = request.header(key, value);
    }
    if let Some(value) = auth_header {
        request = request.header("Authorization", value);
    }
    if let Some(payload) = body {
        request = request.body(payload);
    }

    let response = request.send().await.map_err(|e| format!("网络请求失败: {e}"))?;
    let status = response.status().as_u16();
    let text = response.text().await.map_err(|e| format!("读取响应失败: {e}"))?;
    Ok(HttpResponse { status, body: text })
}


// ------------------------------------------------------------- attachments

#[derive(serde::Serialize)]
pub struct FilePayload {
    pub name: String,
    pub size: u64,
    pub data: String,
}

#[tauri::command]
fn seal_blob(omk: String, blob_id: String, data: String) -> Result<String, String> {
    let raw = crypto::b64_decode(&data)?;
    Ok(crypto::b64_encode(&crypto::seal_blob(&omk, &blob_id, &raw)?))
}

#[tauri::command]
fn open_blob(omk: String, blob_id: String, data: String) -> Result<String, String> {
    let raw = crypto::b64_decode(&data)?;
    let plain = crypto::open_blob(&omk, &blob_id, &raw)?;
    Ok(crypto::b64_encode(&plain))
}

/// 私有条目附件：用身份派生的 personal 密钥加密，其他组织成员即使拿到 blob 也无法解密。
#[tauri::command]
fn seal_private_blob(blob_id: String, data: String, state: State<'_, AppState>) -> Result<String, String> {
    let keys = state.keys()?;
    let key = crypto::b64_encode(&keys.personal_key);
    let raw = crypto::b64_decode(&data)?;
    Ok(crypto::b64_encode(&crypto::seal_blob(&key, &blob_id, &raw)?))
}

#[tauri::command]
fn open_private_blob(blob_id: String, data: String, state: State<'_, AppState>) -> Result<String, String> {
    let keys = state.keys()?;
    let key = crypto::b64_encode(&keys.personal_key);
    let raw = crypto::b64_decode(&data)?;
    let plain = crypto::open_blob(&key, &blob_id, &raw)?;
    Ok(crypto::b64_encode(&plain))
}

#[tauri::command]
fn open_chunked_blob(omk: String, blob_id: String, data: String) -> Result<String, String> {
    let raw = crypto::b64_decode(&data)?;
    let plain = crypto::open_blob_chunked(&omk, &blob_id, &raw)?;
    Ok(crypto::b64_encode(&plain))
}

#[tauri::command]
fn open_private_chunked_blob(blob_id: String, data: String, state: State<'_, AppState>) -> Result<String, String> {
    let keys = state.keys()?;
    let key = crypto::b64_encode(&keys.personal_key);
    let raw = crypto::b64_decode(&data)?;
    let plain = crypto::open_blob_chunked(&key, &blob_id, &raw)?;
    Ok(crypto::b64_encode(&plain))
}

#[tauri::command]
fn seal_chunked_blob(omk: String, blob_id: String, data: String) -> Result<String, String> {
    let raw = crypto::b64_decode(&data)?;
    Ok(crypto::b64_encode(&crypto::seal_blob_chunked(&omk, &blob_id, &raw)?))
}

#[tauri::command]
fn seal_private_chunked_blob(blob_id: String, data: String, state: State<'_, AppState>) -> Result<String, String> {
    let keys = state.keys()?;
    let key = crypto::b64_encode(&keys.personal_key);
    let raw = crypto::b64_decode(&data)?;
    Ok(crypto::b64_encode(&crypto::seal_blob_chunked(&key, &blob_id, &raw)?))
}

#[tauri::command]
fn register_attachment_stream(
    blob_id: String,
    org_id: String,
    scope: String,
    format: Option<String>,
    mime: String,
    omk_chain: Vec<String>,
    state: State<'_, AppState>,
) -> Result<String, String> {
    let mut keys = omk_chain;
    if let Ok(k) = state.keys() {
        let personal = crypto::b64_encode(&k.personal_key);
        if scope == "private" {
            keys.insert(0, personal);
        } else if !keys.contains(&personal) {
            keys.push(personal);
        }
    }
    if keys.is_empty() {
        return Err("缺少解密密钥".into());
    }
    let id = uuid::Uuid::new_v4().to_string();
    let mut map = state
        .media_streams
        .lock()
        .map_err(|_| "媒体流锁损坏".to_string())?;
    if map.len() >= 256 {
        if let Some(first) = map.keys().next().cloned() {
            map.remove(&first);
        }
    }
    map.insert(
        id.clone(),
        MediaStream {
            org_id,
            blob_id,
            mime: if mime.trim().is_empty() {
                "application/octet-stream".into()
            } else {
                mime
            },
            chunked: format.as_deref() == Some("chunked"),
            keys,
        },
    );
    Ok(id)
}

fn parse_byte_range(header: Option<&str>, total: u64) -> Result<(u64, u64, bool), String> {
    if total == 0 {
        return Ok((0, 0, false));
    }
    let Some(header) = header else {
        return Ok((0, total - 1, false));
    };
    let rest = header
        .trim()
        .strip_prefix("bytes=")
        .ok_or_else(|| "不支持的 Range 格式".to_string())?;
    let first = rest.split(',').next().unwrap_or(rest);
    let (a, b) = first.split_once('-').ok_or_else(|| "Range 缺少 -".to_string())?;
    let start = if a.trim().is_empty() {
        let suffix = b.trim().parse::<u64>().map_err(|_| "Range 无效".to_string())?;
        total.saturating_sub(suffix)
    } else {
        a.trim().parse::<u64>().map_err(|_| "Range 无效".to_string())?
    };
    let end = if b.trim().is_empty() {
        total - 1
    } else {
        b.trim()
            .parse::<u64>()
            .map_err(|_| "Range 无效".to_string())?
            .min(total - 1)
    };
    if start >= total || start > end {
        return Err("Range 超出范围".into());
    }
    Ok((start, end, true))
}

fn media_response(
    data: Vec<u8>,
    mime: &str,
    ranged: bool,
    start: u64,
    end: u64,
    total: u64,
) -> http::Response<Vec<u8>> {
    let mut builder = http::Response::builder()
        .status(if ranged { 206 } else { 200 })
        .header("Content-Type", mime)
        .header("Accept-Ranges", "bytes")
        .header("Cache-Control", "private, max-age=300")
        .header("Content-Length", data.len().to_string());
    if ranged {
        builder = builder.header("Content-Range", format!("bytes {start}-{end}/{total}"));
    }
    builder.body(data).unwrap_or_else(|_| http::Response::new(Vec::new()))
}

async fn serve_media_request(
    app: tauri::AppHandle,
    request: http::Request<Vec<u8>>,
) -> http::Response<Vec<u8>> {
    let stream_id = request.uri().path().trim_start_matches('/').to_string();
    let (stream, server, token) = {
        let state = app.state::<AppState>();
        let stream = state
            .media_streams
            .lock()
            .ok()
            .and_then(|map| map.get(&stream_id).cloned());
        let tokens = state.tokens.lock().ok().and_then(|guard| guard.clone());
        match (stream, tokens) {
            (Some(s), Some(t)) => (s, t.server, t.access),
            _ => {
                return http::Response::builder()
                    .status(404)
                    .body(b"stream not found".to_vec())
                    .unwrap();
            }
        }
    };
    let range_header = request
        .headers()
        .get("range")
        .and_then(|v| v.to_str().ok())
        .map(|s| s.to_string());
    let url = format!("{}/v1/orgs/{}/blobs/{}", server, stream.org_id, stream.blob_id);
    let client = match reqwest::Client::builder()
        .timeout(std::time::Duration::from_secs(120))
        .build()
    {
        Ok(c) => c,
        Err(e) => {
            return http::Response::builder()
                .status(500)
                .body(format!("client error: {e}").into_bytes())
                .unwrap();
        }
    };

    if stream.chunked {
        let head = match client
            .head(&url)
            .header("Authorization", format!("Bearer {token}"))
            .send()
            .await
        {
            Ok(r) => r,
            Err(e) => {
                return http::Response::builder()
                    .status(502)
                    .body(format!("上游请求失败: {e}").into_bytes())
                    .unwrap();
            }
        };
        let total_cipher = head
            .headers()
            .get("x-blob-size")
            .and_then(|v| v.to_str().ok())
            .and_then(|s| s.parse::<u64>().ok())
            .unwrap_or(0);
        let chunk_cipher = (crypto::BLOB_CHUNK_SIZE + crypto::BLOB_CHUNK_TAG_LEN) as u64;
        if total_cipher <= 4 {
            return http::Response::builder()
                .status(500)
                .body(b"invalid chunked blob".to_vec())
                .unwrap();
        }
        let body_len = total_cipher - 4;
        let chunks = body_len.div_ceil(chunk_cipher);
        let plain_total = body_len.saturating_sub(chunks * crypto::BLOB_CHUNK_TAG_LEN as u64);
        let (start, end, ranged) = match parse_byte_range(range_header.as_deref(), plain_total) {
            Ok(v) => v,
            Err(msg) => {
                return http::Response::builder()
                    .status(416)
                    .body(msg.into_bytes())
                    .unwrap();
            }
        };
        let chunk_size = crypto::BLOB_CHUNK_SIZE as u64;
        let start_chunk = start / chunk_size;
        let end_chunk = end / chunk_size;
        let cipher_start = 4 + start_chunk * chunk_cipher;
        let cipher_end_excl = (4 + (end_chunk + 1) * chunk_cipher).min(total_cipher);
        let get = match client
            .get(&url)
            .header("Authorization", format!("Bearer {token}"))
            .header("Range", format!("bytes={cipher_start}-{}", cipher_end_excl - 1))
            .send()
            .await
        {
            Ok(r) => r,
            Err(e) => {
                return http::Response::builder()
                    .status(502)
                    .body(format!("上游请求失败: {e}").into_bytes())
                    .unwrap();
            }
        };
        let status = get.status();
        if !status.is_success() {
            return http::Response::builder()
                .status(502)
                .body(format!("上游返回 {status}").into_bytes())
                .unwrap();
        }
        let fetched = match get.bytes().await {
            Ok(b) => b,
            Err(e) => {
                return http::Response::builder()
                    .status(502)
                    .body(format!("读取上游失败: {e}").into_bytes())
                    .unwrap();
            }
        };
        let fetched = if status.as_u16() == 200 && fetched.len() as u64 >= cipher_end_excl {
            fetched
                .slice(cipher_start as usize..cipher_end_excl as usize)
        } else {
            fetched
        };
        let mut plains: Vec<u8> = Vec::new();
        let mut offset = 0usize;
        for index in start_chunk..=end_chunk {
            let chunk_len = if index + 1 == chunks {
                (body_len - index * chunk_cipher) as usize
            } else {
                chunk_cipher as usize
            };
            if offset + chunk_len > fetched.len() {
                return http::Response::builder()
                    .status(502)
                    .body(b"chunk fetch truncated".to_vec())
                    .unwrap();
            }
            let cipher_chunk = &fetched[offset..offset + chunk_len];
            let mut plain_chunk: Option<Vec<u8>> = None;
            for key in &stream.keys {
                if let Ok(p) = crypto::decrypt_blob_chunk(
                    key,
                    &stream.blob_id,
                    index as u32,
                    cipher_chunk,
                ) {
                    plain_chunk = Some(p);
                    break;
                }
            }
            let Some(plain_chunk) = plain_chunk else {
                return http::Response::builder()
                    .status(500)
                    .body(b"chunk decrypt failed".to_vec())
                    .unwrap();
            };
            plains.extend_from_slice(&plain_chunk);
            offset += chunk_len;
        }
        let base = start_chunk * chunk_size;
        let from = (start - base) as usize;
        let to = (end - base + 1) as usize;
        if to > plains.len() {
            return http::Response::builder()
                .status(500)
                .body(b"plain range out of bounds".to_vec())
                .unwrap();
        }
        return media_response(
            plains[from..to].to_vec(),
            &stream.mime,
            ranged,
            start,
            end,
            plain_total,
        );
    }

    // 旧版整段 AES-GCM：整段解密后按 Range 切片
    let get = match client
        .get(&url)
        .header("Authorization", format!("Bearer {token}"))
        .send()
        .await
    {
        Ok(r) => r,
        Err(e) => {
            return http::Response::builder()
                .status(502)
                .body(format!("上游请求失败: {e}").into_bytes())
                .unwrap();
        }
    };
    if !get.status().is_success() {
        return http::Response::builder()
            .status(502)
            .body(b"upstream failed".to_vec())
            .unwrap();
    }
    let sealed = match get.bytes().await {
        Ok(b) => b,
        Err(e) => {
            return http::Response::builder()
                .status(502)
                .body(format!("读取上游失败: {e}").into_bytes())
                .unwrap();
        }
    };
    let mut plain: Option<Vec<u8>> = None;
    for key in &stream.keys {
        if let Ok(p) = crypto::open_blob(key, &stream.blob_id, &sealed) {
            plain = Some(p);
            break;
        }
        if let Ok(p) = crypto::open_blob_chunked(key, &stream.blob_id, &sealed) {
            plain = Some(p);
            break;
        }
    }
    let Some(plain) = plain else {
        return http::Response::builder()
            .status(500)
            .body(b"decrypt failed".to_vec())
            .unwrap();
    };
    let total = plain.len() as u64;
    let (start, end, ranged) = match parse_byte_range(range_header.as_deref(), total) {
        Ok(v) => v,
        Err(msg) => {
            return http::Response::builder()
                .status(416)
                .body(msg.into_bytes())
                .unwrap();
        }
    };
    media_response(
        plain[start as usize..=end as usize].to_vec(),
        &stream.mime,
        ranged,
        start,
        end,
        total,
    )
}

#[tauri::command]
fn cancel_attachment_upload(blob_id: String, state: State<'_, AppState>) -> Result<(), String> {
    let guard = state.uploads.lock().map_err(|_| "上传状态锁损坏".to_string())?;
    if let Some(flag) = guard.get(&blob_id) {
        flag.store(true, Ordering::Relaxed);
    }
    Ok(())
}

/// 从本地路径加密并上传附件：加密与流式上传都在 Rust 侧完成，
/// 通过 `attachment-upload` 事件报告进度，并支持取消。
#[tauri::command]
async fn upload_attachment_file(
    path: String,
    org_id: String,
    blob_id: String,
    scope: String,
    omk: Option<String>,
    app: tauri::AppHandle,
    state: State<'_, AppState>,
) -> Result<u64, String> {
    let meta = std::fs::metadata(&path).map_err(|e| format!("读取文件信息失败: {e}"))?;
    if meta.len() == 0 {
        return Err("附件内容为空".into());
    }
    if meta.len() > 100 * 1024 * 1024 {
        return Err("文件超过 100 MiB 限制".into());
    }
    if !org_id.chars().all(|c| c.is_ascii_hexdigit() || c == '-') {
        return Err("非法组织 ID".into());
    }
    let total_plain = meta.len();
    let emit = |stage: &str, progress: f64| {
        let _ = app.emit(
            "attachment-upload",
            UploadProgress { blob_id: blob_id.clone(), stage: stage.to_string(), progress },
        );
    };
    emit("读取文件中", 0.02);
    let bytes = std::fs::read(&path).map_err(|e| format!("读取文件失败: {e}"))?;
    let key = if scope == "private" {
        let keys = state.keys()?;
        crypto::b64_encode(&keys.personal_key)
    } else {
        omk.ok_or_else(|| "缺少组织密钥".to_string())?
    };
    emit("加密中", 0.1);
    let sealed = crypto::seal_blob_chunked(&key, &blob_id, &bytes)?;
    drop(bytes);

    let (server, token) = {
        let guard = state.tokens.lock().map_err(|_| "令牌锁损坏".to_string())?;
        let t = guard.as_ref().ok_or_else(|| "未登录".to_string())?;
        (t.server.clone(), t.access.clone())
    };
    let cancel = Arc::new(AtomicBool::new(false));
    {
        let mut guard = state.uploads.lock().map_err(|_| "上传状态锁损坏".to_string())?;
        guard.insert(blob_id.clone(), cancel.clone());
    }

    let total_cipher = sealed.len() as u64;
    let stream_app = app.clone();
    let stream_blob = blob_id.clone();
    let stream_cancel = cancel.clone();
    let stream = futures_util::stream::unfold((sealed, 0usize), move |(buf, pos)| {
        let app = stream_app.clone();
        let blob = stream_blob.clone();
        let cancel = stream_cancel.clone();
        async move {
            if pos >= buf.len() {
                return None;
            }
            if cancel.load(Ordering::Relaxed) {
                let end = buf.len();
                return Some((
                    Err(std::io::Error::new(std::io::ErrorKind::Interrupted, "cancelled")),
                    (buf, end),
                ));
            }
            let end = (pos + 256 * 1024).min(buf.len());
            let chunk = buf[pos..end].to_vec();
            let progress = 0.15 + 0.85 * (end as f64 / total_cipher.max(1) as f64);
            let _ = app.emit(
                "attachment-upload",
                UploadProgress { blob_id: blob, stage: "上传中".to_string(), progress },
            );
            Some((Ok::<Vec<u8>, std::io::Error>(chunk), (buf, end)))
        }
    });

    let result: Result<u64, String> = async {
        let client = reqwest::Client::builder()
            .timeout(std::time::Duration::from_secs(600))
            .build()
            .map_err(|e| format!("创建 HTTP 客户端失败: {e}"))?;
        let send = client
            .post(format!("{server}/v1/orgs/{org_id}/blobs"))
            .header("Authorization", format!("Bearer {token}"))
            .header("Content-Type", "application/octet-stream")
            .header("X-Blob-Id", &blob_id)
            .body(reqwest::Body::wrap_stream(stream))
            .send()
            .await;
        let res = match send {
            Ok(res) => res,
            Err(e) => {
                if cancel.load(Ordering::Relaxed) {
                    return Err("已取消上传".into());
                }
                return Err(format!("附件上传失败: {e}"));
            }
        };
        if cancel.load(Ordering::Relaxed) {
            return Err("已取消上传".into());
        }
        if !res.status().is_success() {
            let status = res.status().as_u16();
            return Err(format!("附件上传失败（{status}）"));
        }
        emit("完成", 1.0);
        Ok(total_plain)
    }
    .await;

    if let Ok(mut guard) = state.uploads.lock() {
        guard.remove(&blob_id);
    }
    result
}

#[tauri::command]
fn read_file(path: String) -> Result<FilePayload, String> {
    const MAX: u64 = 100 * 1024 * 1024;
    let meta = std::fs::metadata(&path).map_err(|e| format!("读取文件失败: {e}"))?;
    if meta.len() > MAX {
        return Err("文件超过 100 MiB 限制".into());
    }
    let bytes = std::fs::read(&path).map_err(|e| format!("读取文件失败: {e}"))?;
    let name = std::path::Path::new(&path)
        .file_name()
        .map(|n| n.to_string_lossy().to_string())
        .unwrap_or_else(|| "file".into());
    Ok(FilePayload { name, size: bytes.len() as u64, data: crypto::b64_encode(&bytes) })
}

#[tauri::command]
fn save_file(path: String, data: String) -> Result<(), String> {
    let bytes = crypto::b64_decode(&data)?;
    std::fs::write(&path, bytes).map_err(|e| format!("写入文件失败: {e}"))
}

// ------------------------------------------------------------ binary http

#[derive(serde::Serialize)]
pub struct BinaryResponse {
    pub status: u16,
    pub data: String,
}

/// 二进制上传/下载（附件密文）。返回 Base64，避免 IPC 的 JSON 序列化问题。
#[tauri::command]
async fn http_binary(
    method: String,
    url: String,
    body: Option<String>,
    headers: std::collections::HashMap<String, String>,
    use_auth: Option<bool>,
    state: State<'_, AppState>,
) -> Result<BinaryResponse, String> {
    let client = reqwest::Client::builder()
        .timeout(std::time::Duration::from_secs(300))
        .build()
        .map_err(|e| format!("创建 HTTP 客户端失败: {e}"))?;

    let parsed = reqwest::Method::from_bytes(method.as_bytes())
        .map_err(|_| format!("非法 HTTP 方法: {method}"))?;

    let auth_header = if use_auth.unwrap_or(false) {
        let guard = state.tokens.lock().map_err(|_| "令牌锁损坏".to_string())?;
        auth_token_for_url(&guard, &url).map(|token| format!("Bearer {token}"))
    } else {
        None
    };

    let mut request = client.request(parsed, &url);
    for (key, value) in headers {
        request = request.header(key, value);
    }
    if let Some(value) = auth_header {
        request = request.header("Authorization", value);
    }
    if let Some(payload) = body {
        request = request.body(crypto::b64_decode(&payload)?);
    }

    let response = request.send().await.map_err(|e| format!("网络请求失败: {e}"))?;
    let status = response.status().as_u16();
    let bytes = response.bytes().await.map_err(|e| format!("读取响应失败: {e}"))?;
    Ok(BinaryResponse { status, data: crypto::b64_encode(&bytes) })
}

// ------------------------------------------------------------------- sse

async fn stream_events(
    app: tauri::AppHandle,
    server: String,
    org_id: String,
    token: String,
    since: i64,
) -> Result<(), String> {
    use futures_util::StreamExt;

    let client = reqwest::Client::new();
    let response = client
        .get(format!("{server}/v1/events?orgId={org_id}&since={since}"))
        .header("Authorization", format!("Bearer {token}"))
        .header("Accept", "text/event-stream")
        .send()
        .await
        .map_err(|e| e.to_string())?;

    if !response.status().is_success() {
        return Err(format!("SSE 连接失败: {}", response.status()));
    }

    let mut stream = response.bytes_stream();
    let mut buffer = String::new();

    while let Some(chunk) = stream.next().await {
        let bytes = chunk.map_err(|e| e.to_string())?;
        buffer.push_str(&String::from_utf8_lossy(&bytes));

        while let Some(index) = buffer.find("\n\n") {
            let block: String = buffer.drain(..index + 2).collect();
            let mut event_name = String::from("message");
            let mut data_lines: Vec<String> = Vec::new();
            for line in block.lines() {
                if let Some(name) = line.strip_prefix("event:") {
                    event_name = name.trim().to_string();
                } else if let Some(data) = line.strip_prefix("data:") {
                    data_lines.push(data.trim().to_string());
                }
            }
            if data_lines.is_empty() {
                continue;
            }
            let data = data_lines.join("\n");
            let target = if event_name == "comment" { "yunji-comment" } else { "yunji-change" };
            let _ = app.emit(target, data);
        }
    }
    Ok(())
}

/// 启动组织变更订阅（后台常驻，断线 3 秒重连）。
#[tauri::command]
fn start_events(
    org_id: String,
    since: i64,
    server: String,
    app: tauri::AppHandle,
    state: State<'_, AppState>,
) -> Result<(), String> {
    let token = {
        let guard = state.tokens.lock().map_err(|_| "令牌锁损坏".to_string())?;
        auth_token_for_url(&guard, &server).ok_or_else(|| "未登录或服务端地址不匹配".to_string())?
    };
    let mut guard = state.events.lock().map_err(|_| "事件锁损坏".to_string())?;
    if let Some(handle) = guard.take() {
        handle.abort();
    }

    let handle = tauri::async_runtime::spawn(async move {
        loop {
            if let Err(error) = stream_events(app.clone(), server.clone(), org_id.clone(), token.clone(), since).await {
                let _ = app.emit("yunji-events-error", error);
            }
            tokio::time::sleep(std::time::Duration::from_secs(3)).await;
        }
    });

    *guard = Some(handle);
    Ok(())
}

#[tauri::command]
fn stop_events(state: State<'_, AppState>) -> Result<(), String> {
    let mut guard = state.events.lock().map_err(|_| "事件锁损坏".to_string())?;
    if let Some(handle) = guard.take() {
        handle.abort();
    }
    Ok(())
}


// ------------------------------------------------------------------ export

#[derive(serde::Deserialize)]
pub struct BundleFile {
    pub path: String,
    pub data: String,
}

/// 把明文导出包（Markdown + 附件）写到用户选择的目录。
#[tauri::command]
fn write_bundle(dir: String, files: Vec<BundleFile>) -> Result<usize, String> {
    let root = std::path::PathBuf::from(&dir);
    let mut written = 0usize;

    for file in files {
        let relative = std::path::Path::new(&file.path);
        if relative.is_absolute()
            || relative
                .components()
                .any(|component| matches!(component, std::path::Component::ParentDir))
        {
            return Err(format!("非法导出路径: {}", file.path));
        }

        let target = root.join(relative);
        if !target.starts_with(&root) {
            return Err("导出路径越界".into());
        }
        if let Some(parent) = target.parent() {
            std::fs::create_dir_all(parent).map_err(|e| format!("创建目录失败: {e}"))?;
        }
        let bytes = crypto::b64_decode(&file.data)?;
        std::fs::write(&target, bytes).map_err(|e| format!("写入失败: {e}"))?;
        written += 1;
    }

    Ok(written)
}

/// 归档用「个人密钥」加密：只有持有同一身份串的设备能打开。
#[tauri::command]
fn backup_seal(password: String, data: String) -> Result<String, String> {
    let plaintext = crypto::b64_decode(&data)?;
    Ok(crypto::b64_encode(&crypto::seal_backup(&password, &plaintext)?))
}

#[tauri::command]
fn backup_open(password: String, data: String) -> Result<String, String> {
    let sealed = crypto::b64_decode(&data)?;
    let plaintext = crypto::open_backup(&password, &sealed)?;
    Ok(crypto::b64_encode(&plaintext))
}

#[tauri::command]
fn archive_seal(org_id: String, data: String, state: State<'_, AppState>) -> Result<String, String> {
    let key = crypto::b64_encode(&state.keys()?.personal_key);
    let plaintext = crypto::b64_decode(&data)?;
    Ok(crypto::b64_encode(&crypto::archive_seal(&key, &org_id, &plaintext)?))
}

#[tauri::command]
fn archive_open(org_id: String, data: String, state: State<'_, AppState>) -> Result<String, String> {
    let key = crypto::b64_encode(&state.keys()?.personal_key);
    let sealed = crypto::b64_decode(&data)?;
    Ok(crypto::b64_encode(&crypto::archive_open(&key, &org_id, &sealed)?))
}




#[cfg(test)]
mod account_profile_tests {
    use super::*;

    fn temp_state() -> (AppState, PathBuf) {
        let dir = std::env::temp_dir().join(format!("yunji-account-test-{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&dir).unwrap();
        let conn = store::open(&dir.join("yunji.db")).unwrap();
        let state = AppState {
            data_dir: dir.clone(),
            db: Mutex::new(conn),
            identity: Mutex::new(None),
            events: Mutex::new(None),
            item_keys: Mutex::new(std::collections::HashMap::new()),
            tokens: Mutex::new(None),
            uploads: Mutex::new(std::collections::HashMap::new()),
            media_streams: Mutex::new(std::collections::HashMap::new()),
            close_to_tray: Mutex::new(true),
        };
        (state, dir)
    }

    fn org(org_id: &str, server: &str) -> store::OrgRow {
        store::OrgRow {
            org_id: org_id.to_string(),
            server: server.to_string(),
            name: "测试组织".into(),
            role: "owner".into(),
            omk: crypto::random_key_b64(),
            omk_history: "[]".into(),
            key_version: 1,
            cursor: 0,
            joined_at: "2026-01-01T00:00:00Z".into(),
        }
    }

    #[test]
    fn profiles_keep_servers_and_separate_databases() {
        let (state, dir) = temp_state();
        let (_, id_a) = crypto::generate_identity().unwrap();
        let (_, id_b) = crypto::generate_identity().unwrap();

        let info_a = state.remember_identity(&id_a).unwrap();
        let info_b = crypto::derive(crypto::decode_identity(&id_b).unwrap()).unwrap().account_id();
        state.set_active_server("http://server-a").unwrap();
        {
            let conn = state.db.lock().unwrap();
            store::upsert_org(&conn, &org("11111111-1111-1111-1111-111111111111", "http://server-a")).unwrap();
        }

        state.remember_identity(&id_b).unwrap();
        state.set_active_server("http://server-b").unwrap();
        {
            let conn = state.db.lock().unwrap();
            store::upsert_org(&conn, &org("22222222-2222-2222-2222-222222222222", "http://server-b")).unwrap();
        }

        let profiles = state.load_profiles();
        let a = profiles.profiles.iter().find(|p| p.account_id == info_a.account_id).unwrap();
        assert_eq!(a.server, "http://server-a");
        let b = profiles.profiles.iter().find(|p| p.account_id == info_b).unwrap();
        assert_eq!(b.server, "http://server-b");

        // 切回 A：恢复 A 的服务器与独立数据库
        state.remember_identity(&id_a).unwrap();
        assert_eq!(state.load_profiles().active, info_a.account_id);
        let orgs = {
            let conn = state.db.lock().unwrap();
            store::list_orgs(&conn, "http://server-a").unwrap()
        };
        assert_eq!(orgs.len(), 1);
        assert_eq!(orgs[0].org_id, "11111111-1111-1111-1111-111111111111");

        // A 的 server 在多次激活后仍保留
        assert_eq!(state.load_profiles().profiles.iter().find(|p| p.account_id == info_a.account_id).unwrap().server, "http://server-a");

        let _ = fs::remove_dir_all(dir);
    }
}
