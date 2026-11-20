mod crypto;
mod store;

use std::fs;
use std::path::PathBuf;
use std::sync::Mutex;
use tauri::{Emitter, Manager, State};

pub struct AppState {
    data_dir: PathBuf,
    db: Mutex<rusqlite::Connection>,
    identity: Mutex<Option<String>>,
    events: Mutex<Option<tauri::async_runtime::JoinHandle<()>>>,
}

impl AppState {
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

fn write_identity_file(path: &PathBuf, identity: &str) -> Result<(), String> {
    fs::write(path, identity).map_err(|e| format!("写入身份文件失败: {e}"))?;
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
    let (keys, identity) = crypto::generate_identity()?;
    write_identity_file(&state.identity_path(), &identity)?;
    *state.identity.lock().map_err(|_| "身份状态锁损坏".to_string())? = Some(identity.clone());
    Ok(crypto::identity_info(&keys, identity))
}

#[tauri::command]
fn identity_import(identity: String, state: State<'_, AppState>) -> Result<crypto::IdentityInfo, String> {
    let seed = crypto::decode_identity(&identity)?;
    let keys = crypto::derive(seed)?;
    let normalized = crypto::encode_identity(&seed);
    write_identity_file(&state.identity_path(), &normalized)?;
    *state.identity.lock().map_err(|_| "身份状态锁损坏".to_string())? = Some(normalized.clone());
    Ok(crypto::identity_info(&keys, normalized))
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
    let _ = fs::remove_file(state.identity_path());
    *state.identity.lock().map_err(|_| "身份状态锁损坏".to_string())? = None;
    Ok(())
}

#[tauri::command]
fn sign_auth(challenge_id: String, nonce: String, state: State<'_, AppState>) -> Result<String, String> {
    Ok(crypto::sign_auth(&state.keys()?, &challenge_id, &nonce))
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

fn decrypt_rows(state: &AppState, mut rows: Vec<store::ItemRow>) -> Vec<store::ItemRow> {
    for row in &mut rows {
        row.payload = open_payload(state, &row.payload);
    }
    rows
}

#[tauri::command]
fn org_list(state: State<'_, AppState>) -> Result<Vec<store::OrgRow>, String> {
    let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
    store::list_orgs(&conn).map_err(|e| e.to_string())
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
    Ok(row.map(|mut r| {
        r.payload = open_payload(&state, &r.payload);
        r
    }))
}

#[tauri::command]
fn item_save(item: store::ItemRow, state: State<'_, AppState>) -> Result<(), String> {
    let mut sealed = item;
    sealed.payload = seal_payload(&state, &sealed.payload)?;
    let conn = state.db.lock().map_err(|_| "数据库锁损坏".to_string())?;
    store::save_item(&conn, &sealed).map_err(|e| e.to_string())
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
    tauri::Builder::default()
        .plugin(tauri_plugin_dialog::init())
        .plugin(tauri_plugin_notification::init())
        .plugin(tauri_plugin_opener::init())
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
            let conn = store::open(&data_dir.join("knot.db"))?;
            let identity = fs::read_to_string(data_dir.join("identity.key"))
                .ok()
                .map(|s| s.trim().to_string())
                .filter(|s| !s.is_empty());

            app.manage(AppState {
                data_dir,
                db: Mutex::new(conn),
                identity: Mutex::new(identity),
                events: Mutex::new(None),
            });
            Ok(())
        })
        .invoke_handler(tauri::generate_handler![
            identity_create,
            identity_import,
            identity_current,
            identity_logout,
            sign_auth,
            org_list,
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
            item_get,
            item_save,
            item_delete,
            item_mark_synced,
            cursor_set,
            new_omk,
            seal_audit,
            open_audit,
            seal_to_self,
            open_from_self,
            seal_item,
            open_item,
            invite_create,
            invite_parse,
            http_request,
            seal_blob,
            open_blob,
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

/// 所有网络请求经由 Rust 发出：绕开 WebView 的混合内容/CORS 限制，
/// 令牌不暴露给页面脚本，Android/iOS 也不受明文流量策略影响。
#[tauri::command]
async fn http_request(
    method: String,
    url: String,
    body: Option<String>,
    headers: std::collections::HashMap<String, String>,
) -> Result<HttpResponse, String> {
    let client = reqwest::Client::builder()
        .timeout(std::time::Duration::from_secs(60))
        .build()
        .map_err(|e| format!("创建 HTTP 客户端失败: {e}"))?;

    let parsed = reqwest::Method::from_bytes(method.as_bytes())
        .map_err(|_| format!("非法 HTTP 方法: {method}"))?;

    let mut request = client.request(parsed, &url);
    for (key, value) in headers {
        request = request.header(key, value);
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
) -> Result<BinaryResponse, String> {
    let client = reqwest::Client::builder()
        .timeout(std::time::Duration::from_secs(300))
        .build()
        .map_err(|e| format!("创建 HTTP 客户端失败: {e}"))?;

    let parsed = reqwest::Method::from_bytes(method.as_bytes())
        .map_err(|_| format!("非法 HTTP 方法: {method}"))?;

    let mut request = client.request(parsed, &url);
    for (key, value) in headers {
        request = request.header(key, value);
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
            for line in block.lines() {
                if let Some(data) = line.strip_prefix("data:") {
                    let _ = app.emit("knot-change", data.trim().to_string());
                }
            }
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
    token: String,
    app: tauri::AppHandle,
    state: State<'_, AppState>,
) -> Result<(), String> {
    let mut guard = state.events.lock().map_err(|_| "事件锁损坏".to_string())?;
    if let Some(handle) = guard.take() {
        handle.abort();
    }

    let handle = tauri::async_runtime::spawn(async move {
        loop {
            if let Err(error) = stream_events(app.clone(), server.clone(), org_id.clone(), token.clone(), since).await {
                let _ = app.emit("knot-events-error", error);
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
