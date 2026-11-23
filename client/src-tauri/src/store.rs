use rusqlite::{Connection, params, OptionalExtension};
use serde::{Deserialize, Serialize};
use std::path::Path;

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct OrgRow {
    pub org_id: String,
    /// 所属服务器地址，用于多服务器数据隔离
    #[serde(default)]
    pub server: String,
    pub name: String,
    pub role: String,
    pub omk: String,
    /// 历史 OMK（JSON 数组，旧→新），旧版本密文/审计仍可解开
    #[serde(default)]
    pub omk_history: String,
    pub key_version: i64,
    pub cursor: i64,
    pub joined_at: String,
}

fn default_scope() -> String {
    "org".to_string()
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ItemRow {
    pub item_id: String,
    pub org_id: String,
    pub item_type: String,
    pub payload: String,
    #[serde(default = "default_scope")]
    pub scope: String,
    #[serde(default)]
    pub base_payload: String,
    #[serde(default)]
    pub locked: bool,
    #[serde(skip_serializing, default)]
    pub lock_wrap: String,
    pub rev: i64,
    pub dirty: bool,
    pub deleted: bool,
    pub updated_at: String,
}

pub fn open(path: &Path) -> rusqlite::Result<Connection> {
    let conn = Connection::open(path)?;
    #[cfg(unix)]
    {
        // 本地库里是加密后的内容，但仍收紧到仅当前用户可读
        use std::os::unix::fs::PermissionsExt;
        let _ = std::fs::set_permissions(path, std::fs::Permissions::from_mode(0o600));
    }
    conn.pragma_update(None, "journal_mode", "WAL")?;
    conn.pragma_update(None, "foreign_keys", "ON")?;
    conn.execute_batch(
        r#"
        CREATE TABLE IF NOT EXISTS meta(
            k TEXT PRIMARY KEY,
            v TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS orgs(
            org_id      TEXT PRIMARY KEY,
            server      TEXT NOT NULL DEFAULT '',
            name        TEXT NOT NULL,
            role        TEXT NOT NULL,
            omk         TEXT NOT NULL,
            omk_history TEXT NOT NULL DEFAULT '[]',
            key_version INTEGER NOT NULL DEFAULT 1,
            cursor      INTEGER NOT NULL DEFAULT 0,
            joined_at   TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS items(
            item_id    TEXT PRIMARY KEY,
            org_id     TEXT NOT NULL,
            item_type  TEXT NOT NULL,
            payload    TEXT NOT NULL,
            scope      TEXT NOT NULL DEFAULT 'org',
            base_payload TEXT NOT NULL DEFAULT '',
            locked     INTEGER NOT NULL DEFAULT 0,
            lock_wrap  TEXT NOT NULL DEFAULT '',
            rev        INTEGER NOT NULL DEFAULT 0,
            dirty      INTEGER NOT NULL DEFAULT 1,
            deleted    INTEGER NOT NULL DEFAULT 0,
            updated_at TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_items_org ON items(org_id, updated_at DESC);
        "#,
    )?;

    // 旧库补列（SQLite 不支持 IF NOT EXISTS）
    let has_scope: bool = conn
        .prepare("PRAGMA table_info(items)")?
        .query_map([], |row| row.get::<_, String>(1))?
        .filter_map(Result::ok)
        .any(|name| name == "scope");
    if !has_scope {
        conn.execute("ALTER TABLE items ADD COLUMN scope TEXT NOT NULL DEFAULT 'org'", [])?;
    }

    let has_base: bool = conn
        .prepare("PRAGMA table_info(items)")?
        .query_map([], |row| row.get::<_, String>(1))?
        .filter_map(Result::ok)
        .any(|name| name == "base_payload");
    if !has_base {
        conn.execute("ALTER TABLE items ADD COLUMN base_payload TEXT NOT NULL DEFAULT ''", [])?;
    }

    let org_columns: Vec<String> = conn
        .prepare("PRAGMA table_info(orgs)")?
        .query_map([], |row| row.get::<_, String>(1))?
        .filter_map(Result::ok)
        .collect();
    if !org_columns.iter().any(|c| c == "server") {
        conn.execute("ALTER TABLE orgs ADD COLUMN server TEXT NOT NULL DEFAULT ''", [])?;
    }
    if !org_columns.iter().any(|c| c == "omk_history") {
        conn.execute("ALTER TABLE orgs ADD COLUMN omk_history TEXT NOT NULL DEFAULT '[]'", [])?;
    }

    let columns: Vec<String> = conn
        .prepare("PRAGMA table_info(items)")?
        .query_map([], |row| row.get::<_, String>(1))?
        .filter_map(Result::ok)
        .collect();
    if !columns.iter().any(|c| c == "locked") {
        conn.execute("ALTER TABLE items ADD COLUMN locked INTEGER NOT NULL DEFAULT 0", [])?;
    }
    if !columns.iter().any(|c| c == "lock_wrap") {
        conn.execute("ALTER TABLE items ADD COLUMN lock_wrap TEXT NOT NULL DEFAULT ''", [])?;
    }

    Ok(conn)
}

pub fn list_orgs(conn: &Connection, server: &str) -> rusqlite::Result<Vec<OrgRow>> {
    let mut stmt = conn.prepare(
        "SELECT org_id, server, name, role, omk, omk_history, key_version, cursor, joined_at
         FROM orgs WHERE server = ?1 ORDER BY joined_at",
    )?;
    let rows = stmt.query_map(params![server], |r| {
        Ok(OrgRow {
            org_id: r.get(0)?,
            server: r.get(1)?,
            name: r.get(2)?,
            role: r.get(3)?,
            omk: r.get(4)?,
            omk_history: r.get(5)?,
            key_version: r.get(6)?,
            cursor: r.get(7)?,
            joined_at: r.get(8)?,
        })
    })?;
    rows.collect()
}

pub fn upsert_org(conn: &Connection, org: &OrgRow) -> rusqlite::Result<()> {
    conn.execute(
        "INSERT INTO orgs(org_id, server, name, role, omk, omk_history, key_version, cursor, joined_at)
         VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9)
         ON CONFLICT(org_id) DO UPDATE SET
            server = excluded.server,
            name = excluded.name,
            role = excluded.role,
            omk  = excluded.omk,
            omk_history = excluded.omk_history,
            key_version = excluded.key_version",
        params![org.org_id, org.server, org.name, org.role, org.omk, org.omk_history, org.key_version, org.cursor, org.joined_at],
    )?;
    Ok(())
}

pub fn remove_org(conn: &Connection, org_id: &str) -> rusqlite::Result<()> {
    conn.execute("DELETE FROM items WHERE org_id = ?1", params![org_id])?;
    conn.execute("DELETE FROM orgs WHERE org_id = ?1", params![org_id])?;
    Ok(())
}

pub fn reset_cursor(conn: &Connection, org_id: &str) -> rusqlite::Result<()> {
    conn.execute("UPDATE orgs SET cursor = 0 WHERE org_id = ?1", params![org_id])?;
    Ok(())
}

pub fn set_cursor(conn: &Connection, org_id: &str, cursor: i64) -> rusqlite::Result<()> {
    conn.execute(
        "UPDATE orgs SET cursor = MAX(cursor, ?2) WHERE org_id = ?1",
        params![org_id, cursor],
    )?;
    Ok(())
}

pub fn list_items(conn: &Connection, org_id: &str) -> rusqlite::Result<Vec<ItemRow>> {
    let mut stmt = conn.prepare(
        "SELECT item_id, org_id, item_type, payload, scope, base_payload, locked, lock_wrap, rev, dirty, deleted, updated_at
         FROM items WHERE org_id = ?1 AND deleted = 0
         ORDER BY updated_at DESC",
    )?;
    let rows = stmt.query_map(params![org_id], map_item)?;
    rows.collect()
}

pub fn list_deleted(conn: &Connection, org_id: &str) -> rusqlite::Result<Vec<ItemRow>> {
    let mut stmt = conn.prepare(
        "SELECT item_id, org_id, item_type, payload, scope, base_payload, locked, lock_wrap, rev, dirty, deleted, updated_at
         FROM items WHERE org_id = ?1 AND deleted = 1
         ORDER BY updated_at DESC LIMIT 200",
    )?;
    let rows = stmt.query_map(params![org_id], map_item)?;
    rows.collect()
}

/// 彻底删除本地副本（服务端墓碑由清理任务处理）。
pub fn purge(conn: &Connection, item_id: &str) -> rusqlite::Result<()> {
    conn.execute("DELETE FROM items WHERE item_id = ?1", params![item_id])?;
    Ok(())
}

pub fn purge_all_deleted(conn: &Connection, org_id: &str) -> rusqlite::Result<usize> {
    conn.execute("DELETE FROM items WHERE org_id = ?1 AND deleted = 1", params![org_id])
}

pub fn list_dirty(conn: &Connection, org_id: &str) -> rusqlite::Result<Vec<ItemRow>> {
    let mut stmt = conn.prepare(
        "SELECT item_id, org_id, item_type, payload, scope, base_payload, locked, lock_wrap, rev, dirty, deleted, updated_at
         FROM items WHERE org_id = ?1 AND dirty = 1",
    )?;
    let rows = stmt.query_map(params![org_id], map_item)?;
    rows.collect()
}

pub fn get_item(conn: &Connection, item_id: &str) -> rusqlite::Result<Option<ItemRow>> {
    conn.query_row(
        "SELECT item_id, org_id, item_type, payload, scope, base_payload, locked, lock_wrap, rev, dirty, deleted, updated_at
         FROM items WHERE item_id = ?1",
        params![item_id],
        map_item,
    )
    .optional()
}

pub fn save_item(conn: &Connection, item: &ItemRow) -> rusqlite::Result<()> {
    conn.execute(
        "INSERT INTO items(item_id, org_id, item_type, payload, scope, base_payload, locked, lock_wrap, rev, dirty, deleted, updated_at)
         VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12)
         ON CONFLICT(item_id) DO UPDATE SET
            item_type = excluded.item_type,
            payload   = excluded.payload,
            scope     = excluded.scope,
            base_payload = excluded.base_payload,
            rev       = excluded.rev,
            dirty     = excluded.dirty,
            deleted   = excluded.deleted,
            updated_at = excluded.updated_at",
        params![
            item.item_id,
            item.org_id,
            item.item_type,
            item.payload,
            item.scope,
            item.base_payload,
            item.locked as i32,
            item.lock_wrap,
            item.rev,
            item.dirty as i32,
            item.deleted as i32,
            item.updated_at
        ],
    )?;
    Ok(())
}

/// 同步成功后把当前明文记为基线，下一次推送用它算 diff。
pub fn mark_synced(conn: &Connection, item_id: &str, rev: i64, updated_at: &str) -> rusqlite::Result<()> {
    conn.execute(
        "UPDATE items SET rev = ?2, dirty = 0, updated_at = ?3, base_payload = payload WHERE item_id = ?1",
        params![item_id, rev, updated_at],
    )?;
    Ok(())
}

pub fn delete_local(conn: &Connection, item_id: &str) -> rusqlite::Result<()> {
    conn.execute("DELETE FROM items WHERE item_id = ?1", params![item_id])?;
    Ok(())
}

fn map_item(r: &rusqlite::Row<'_>) -> rusqlite::Result<ItemRow> {
    Ok(ItemRow {
        item_id: r.get(0)?,
        org_id: r.get(1)?,
        item_type: r.get(2)?,
        payload: r.get(3)?,
        scope: r.get(4)?,
        base_payload: r.get(5)?,
        locked: r.get::<_, i32>(6)? != 0,
        lock_wrap: r.get(7)?,
        rev: r.get(8)?,
        dirty: r.get::<_, i32>(9)? != 0,
        deleted: r.get::<_, i32>(10)? != 0,
        updated_at: r.get(11)?,
    })
}


/// 设置/清除密码锁（payload/base 已由调用方按锁定格式处理）。
pub fn set_locked(
    conn: &Connection,
    item_id: &str,
    locked: bool,
    lock_wrap: &str,
    payload: &str,
    base_payload: &str,
    dirty: Option<bool>,
) -> rusqlite::Result<()> {
    match dirty {
        Some(flag) => conn.execute(
            "UPDATE items SET locked = ?2, lock_wrap = ?3, payload = ?4, base_payload = ?5, dirty = ?6 WHERE item_id = ?1",
            params![item_id, locked as i32, lock_wrap, payload, base_payload, flag as i32],
        )?,
        None => conn.execute(
            "UPDATE items SET locked = ?2, lock_wrap = ?3, payload = ?4, base_payload = ?5 WHERE item_id = ?1",
            params![item_id, locked as i32, lock_wrap, payload, base_payload],
        )?,
    };
    Ok(())
}

/// 从远端接收一个密码锁定的条目：先缓存密文，解锁后再转成本地格式。
pub fn adopt_locked(
    conn: &Connection,
    item: &ItemRow,
    lock_wrap: &str,
    nonce_b64: &str,
    ciphertext_b64: &str,
) -> rusqlite::Result<()> {
    let payload = format!("r2:{nonce_b64}:{ciphertext_b64}");
    conn.execute(
        "INSERT INTO items(item_id, org_id, item_type, payload, scope, base_payload, locked, lock_wrap, rev, dirty, deleted, updated_at)
         VALUES(?1, ?2, ?3, ?4, ?5, '', 1, ?6, ?7, 0, 0, ?8)
         ON CONFLICT(item_id) DO UPDATE SET
            item_type = excluded.item_type,
            payload   = excluded.payload,
            scope     = excluded.scope,
            locked    = 1,
            lock_wrap = excluded.lock_wrap,
            rev       = excluded.rev,
            dirty     = 0,
            deleted   = 0,
            updated_at = excluded.updated_at",
        params![
            item.item_id,
            item.org_id,
            item.item_type,
            payload,
            item.scope,
            lock_wrap,
            item.rev,
            item.updated_at
        ],
    )?;
    Ok(())
}


/// 旧版本升级：把没有服务器标记的组织归到当前服务器一次。
pub fn bind_legacy_orgs(conn: &Connection, server: &str) -> rusqlite::Result<usize> {
    conn.execute("UPDATE orgs SET server = ?1 WHERE server = ''", params![server])
}
