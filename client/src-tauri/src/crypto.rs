//! Yunji 密码学核心（与 server/src/Yunji.Core 保持逐字节一致）。
//!
//! 身份串：yunji1 + Base58(0x01 || seed(32) || CRC32(seed).to_be_bytes())
//! 派生：HKDF-SHA256(seed, info="yunji/sign/ed25519/v1" | "yunji/enc/x25519/v1" | "yunji/vault/v1")
//! 条目：AES-256-GCM(item_key)，item_key 由 OMK 派生的 wrap key 包裹。

use aes_gcm::aead::{Aead, KeyInit, Payload};
use aes_gcm::{Aes256Gcm, Nonce};
use ed25519_dalek::{Signer, SigningKey};
use hkdf::Hkdf;
use rand::rngs::OsRng;
use rand::RngCore;
use sha2::Sha256;
use x25519_dalek::{PublicKey as XPublicKey, StaticSecret};

pub const IDENTITY_PREFIX: &str = "yunji1";
pub const INVITE_PREFIX: &str = "yji1";
const SEED_LEN: usize = 32;

#[derive(Debug, Clone, serde::Serialize)]
pub struct IdentityInfo {
    pub identity: String,
    pub account_id: String,
    pub sign_public_key: String,
    pub enc_public_key: String,
}

#[derive(Debug, Clone, serde::Serialize)]
pub struct InviteInfo {
    pub invite_string: String,
    pub org_id: String,
    pub secret: String,
    pub omk: String,
    pub key_version: u32,
    pub expires_at: i64,
    pub invite_id: String,
    pub secret_hash: String,
}

#[derive(Debug, Clone, serde::Serialize)]
pub struct SealedItem {
    pub wrapped_key: String,
    pub nonce: String,
    pub ciphertext: String,
}

pub fn b64_encode(data: &[u8]) -> String {
    use base64::{engine::general_purpose::STANDARD, Engine};
    STANDARD.encode(data)
}

pub fn b64_decode(data: &str) -> Result<Vec<u8>, String> {
    use base64::{engine::general_purpose::STANDARD, Engine};
    STANDARD.decode(data).map_err(|e| format!("Base64 解码失败: {e}"))
}

pub fn hkdf32(ikm: &[u8], info: &str) -> Result<[u8; 32], String> {
    let hk = Hkdf::<Sha256>::new(None, ikm);
    let mut okm = [0u8; 32];
    hk.expand(info.as_bytes(), &mut okm)
        .map_err(|e| format!("HKDF 派生失败: {e}"))?;
    Ok(okm)
}

fn random_bytes<const N: usize>() -> [u8; N] {
    let mut buf = [0u8; N];
    OsRng.fill_bytes(&mut buf);
    buf
}

pub fn aes_encrypt(key: &[u8], plaintext: &[u8], aad: &[u8]) -> Result<Vec<u8>, String> {
    let cipher = Aes256Gcm::new_from_slice(key).map_err(|e| format!("AES 初始化失败: {e}"))?;
    let nonce_bytes = random_bytes::<12>();
    let ciphertext = cipher
        .encrypt(Nonce::from_slice(&nonce_bytes), Payload { msg: plaintext, aad })
        .map_err(|e| format!("AES 加密失败: {e}"))?;
    let mut out = Vec::with_capacity(12 + ciphertext.len());
    out.extend_from_slice(&nonce_bytes);
    out.extend_from_slice(&ciphertext);
    Ok(out)
}

pub fn aes_decrypt(key: &[u8], data: &[u8], aad: &[u8]) -> Result<Vec<u8>, String> {
    if data.len() < 12 + 16 {
        return Err("密文长度不合法".into());
    }
    let cipher = Aes256Gcm::new_from_slice(key).map_err(|e| format!("AES 初始化失败: {e}"))?;
    let (nonce_bytes, ciphertext) = data.split_at(12);
    cipher
        .decrypt(Nonce::from_slice(nonce_bytes), Payload { msg: ciphertext, aad })
        .map_err(|_| "解密失败（密钥错误或数据被篡改）".to_string())
}

// ---------------------------------------------------------------- identity

pub struct Keys {
    #[allow(dead_code)]
    pub seed: [u8; 32],
    pub sign_seed: [u8; 32],
    pub sign_public: [u8; 32],
    pub enc_secret: [u8; 32],
    pub enc_public: [u8; 32],
    pub vault_key: [u8; 32],
    /// 仅自己可见条目使用的对称密钥（其他成员无法解密）
    pub personal_key: [u8; 32],
}

impl Keys {
    pub fn account_id(&self) -> String {
        bs58::encode(self.sign_public).into_string()
    }
}

pub fn derive(seed: [u8; 32]) -> Result<Keys, String> {
    let sign_seed = hkdf32(&seed, "yunji/sign/ed25519/v1")?;
    let enc_secret = hkdf32(&seed, "yunji/enc/x25519/v1")?;
    let vault_key = hkdf32(&seed, "yunji/vault/v1")?;
    let personal_key = hkdf32(&seed, "yunji/personal/v1")?;

    let signing = SigningKey::from_bytes(&sign_seed);
    let sign_public = signing.verifying_key().to_bytes();
    let enc_public = XPublicKey::from(&StaticSecret::from(enc_secret)).to_bytes();

    Ok(Keys { seed, sign_seed, sign_public, enc_secret, enc_public, vault_key, personal_key })
}

pub fn generate_identity() -> Result<(Keys, String), String> {
    let seed = random_bytes::<32>();
    let keys = derive(seed)?;
    let text = encode_identity(&seed);
    Ok((keys, text))
}

pub fn encode_identity(seed: &[u8; 32]) -> String {
    let mut payload = Vec::with_capacity(1 + SEED_LEN + 4);
    payload.push(0x01);
    payload.extend_from_slice(seed);
    payload.extend_from_slice(&crc32fast::hash(seed).to_be_bytes());
    format!("{IDENTITY_PREFIX}{}", bs58::encode(payload).into_string())
}

pub fn normalize_identity(input: &str) -> String {
    input
        .chars()
        .filter(|c| !c.is_whitespace() && *c != '-' && *c != '\u{2013}' && *c != '\u{2014}')
        .collect()
}

pub fn decode_identity(input: &str) -> Result<[u8; 32], String> {
    let text = normalize_identity(input);
    let body = text
        .strip_prefix(IDENTITY_PREFIX)
        .ok_or_else(|| "身份串必须以 yunji1 开头".to_string())?;
    let payload = bs58::decode(body).into_vec().map_err(|e| format!("身份串不是合法 Base58: {e}"))?;
    if payload.len() != 1 + SEED_LEN + 4 {
        return Err("身份串长度不正确".into());
    }
    if payload[0] != 0x01 {
        return Err(format!("不支持的身份串版本: {}", payload[0]));
    }
    let seed = &payload[1..1 + SEED_LEN];
    let checksum = &payload[1 + SEED_LEN..];
    if crc32fast::hash(seed).to_be_bytes() != checksum {
        return Err("身份串校验失败（可能抄写有误）".into());
    }
    let mut out = [0u8; 32];
    out.copy_from_slice(seed);
    Ok(out)
}

pub fn identity_info(keys: &Keys, identity: String) -> IdentityInfo {
    IdentityInfo {
        identity,
        account_id: keys.account_id(),
        sign_public_key: b64_encode(&keys.sign_public),
        enc_public_key: b64_encode(&keys.enc_public),
    }
}

/// 登录签名原文：yunji-auth-v1\n{challengeId}\n{base64(nonce)}
pub fn sign_auth(keys: &Keys, challenge_id: &str, nonce_b64: &str) -> String {
    let message = format!("yunji-auth-v1\n{challenge_id}\n{nonce_b64}");
    let signing = SigningKey::from_bytes(&keys.sign_seed);
    b64_encode(&signing.sign(message.as_bytes()).to_bytes())
}

// ------------------------------------------------------------------ invite

fn org_bytes(org_id: &str) -> Result<[u8; 16], String> {
    let uuid = uuid::Uuid::parse_str(org_id).map_err(|_| "orgId 必须是 UUID".to_string())?;
    Ok(*uuid.as_bytes())
}

fn item_aad(item_id: &str, item_type: &str) -> Vec<u8> {
    let mut aad = item_id.as_bytes().to_vec();
    aad.push(b'|');
    aad.extend_from_slice(item_type.as_bytes());
    aad
}

/// 生成直通邀请串。OMK 仅存在于串内密文中，服务端永远拿不到。
pub fn create_invite(
    org_id: &str,
    omk_b64: &str,
    invite_id: &str,
    key_version: u32,
    expires_at: i64,
) -> Result<InviteInfo, String> {
    let org = org_bytes(org_id)?;
    let invite_uuid = uuid::Uuid::parse_str(invite_id)
        .map_err(|_| "inviteId 必须是 UUID".to_string())?;
    let omk = b64_decode(omk_b64)?;
    if omk.len() != 32 {
        return Err("OMK 必须是 32 字节".into());
    }

    let secret = random_bytes::<16>();
    let key = hkdf32(&secret, "yunji/invite/v1")?;

    let mut plaintext = Vec::with_capacity(76);
    plaintext.extend_from_slice(&org);
    plaintext.extend_from_slice(&omk);
    plaintext.extend_from_slice(&key_version.to_be_bytes());
    plaintext.extend_from_slice(&expires_at.to_be_bytes());
    plaintext.extend_from_slice(invite_uuid.as_bytes());

    let blob = aes_encrypt(&key, &plaintext, &org)?;
    let invite_string = format!(
        "{INVITE_PREFIX}.{}.{}.{}",
        bs58::encode(org).into_string(),
        bs58::encode(secret).into_string(),
        bs58::encode(&blob).into_string()
    );

    use sha2::Digest;
    let secret_hash = Sha256::digest(secret);

    Ok(InviteInfo {
        invite_string,
        org_id: uuid::Uuid::from_bytes(org).to_string(),
        secret: bs58::encode(secret).into_string(),
        omk: b64_encode(&omk),
        key_version,
        expires_at,
        invite_id: invite_uuid.to_string(),
        secret_hash: b64_encode(&secret_hash),
    })
}

pub fn parse_invite(invite_string: &str) -> Result<InviteInfo, String> {
    let parts: Vec<&str> = invite_string.trim().split('.').collect();
    if parts.len() != 4 || parts[0] != INVITE_PREFIX {
        return Err("邀请串格式不正确".into());
    }
    let org = bs58::decode(parts[1]).into_vec().map_err(|_| "邀请串组织段损坏".to_string())?;
    if org.len() != 16 {
        return Err("邀请串组织段长度不正确".into());
    }
    let secret = bs58::decode(parts[2]).into_vec().map_err(|_| "邀请串密钥段损坏".to_string())?;
    let blob = bs58::decode(parts[3]).into_vec().map_err(|_| "邀请串数据段损坏".to_string())?;

    let key = hkdf32(&secret, "yunji/invite/v1")?;
    let plaintext = aes_decrypt(&key, &blob, &org)?;
    if plaintext.len() != 76 {
        return Err("邀请数据长度不正确".into());
    }

    let key_version = u32::from_be_bytes(plaintext[48..52].try_into().unwrap());
    let expires_at = i64::from_be_bytes(plaintext[52..60].try_into().unwrap());
    let invite_uuid = uuid::Uuid::from_slice(&plaintext[60..76]).map_err(|_| "邀请 ID 损坏".to_string())?;

    use sha2::Digest;
    Ok(InviteInfo {
        invite_string: invite_string.trim().to_string(),
        org_id: uuid::Uuid::from_slice(&org).unwrap().to_string(),
        secret: bs58::encode(&secret).into_string(),
        omk: b64_encode(&plaintext[16..48]),
        key_version,
        expires_at,
        invite_id: invite_uuid.to_string(),
        secret_hash: b64_encode(&Sha256::digest(&secret)),
    })
}

// -------------------------------------------------------------------- items

pub fn seal_item(omk_b64: &str, item_id: &str, item_type: &str, plaintext: &[u8]) -> Result<SealedItem, String> {
    let omk = b64_decode(omk_b64)?;
    let wrap_key = hkdf32(&omk, "yunji/org/wrap/v1")?;
    let item_key = random_bytes::<32>();

    let aad = item_aad(item_id, item_type);
    let wrapped = aes_encrypt(&wrap_key, &item_key, &aad)?;
    let sealed = aes_encrypt(&item_key, plaintext, &aad)?;

    Ok(SealedItem {
        wrapped_key: b64_encode(&wrapped),
        nonce: b64_encode(&sealed[..12]),
        ciphertext: b64_encode(&sealed[12..]),
    })
}

pub fn open_item(
    omk_b64: &str,
    item_id: &str,
    item_type: &str,
    wrapped_key_b64: &str,
    nonce_b64: &str,
    ciphertext_b64: &str,
) -> Result<String, String> {
    let omk = b64_decode(omk_b64)?;
    let wrap_key = hkdf32(&omk, "yunji/org/wrap/v1")?;
    let wrapped = b64_decode(wrapped_key_b64)?;
    let nonce = b64_decode(nonce_b64)?;
    let ciphertext = b64_decode(ciphertext_b64)?;

    let aad = item_aad(item_id, item_type);
    let item_key = aes_decrypt(&wrap_key, &wrapped, &aad)?;

    let mut joined = Vec::with_capacity(nonce.len() + ciphertext.len());
    joined.extend_from_slice(&nonce);
    joined.extend_from_slice(&ciphertext);

    let plaintext = aes_decrypt(&item_key, &joined, &aad)?;
    String::from_utf8(plaintext).map_err(|_| "明文不是合法 UTF-8".to_string())
}

pub const ITEM_ENVELOPE_MAGIC: &[u8; 4] = b"YJE1";

/// 按成员封装条目密钥：wrapped_key = YJE1 || count || [id_len || accountId || env_len || env]...
/// 每个 envelope 用成员的 X25519 公钥密封 item_key，AAD 绑定 item_id。
pub fn seal_item_envelopes(
    item_id: &str,
    item_type: &str,
    plaintext: &[u8],
    recipients: &[(String, Vec<u8>)],
) -> Result<SealedItem, String> {
    if recipients.is_empty() {
        return Err("没有可用的接收成员公钥".into());
    }
    let item_key = random_bytes::<32>();
    let aad = item_aad(item_id, item_type);
    let sealed = aes_encrypt(&item_key, plaintext, &aad)?;

    let mut wrapped = Vec::new();
    wrapped.extend_from_slice(ITEM_ENVELOPE_MAGIC);
    wrapped.extend_from_slice(&(recipients.len() as u32).to_be_bytes());
    for (account_id, pk) in recipients {
        if pk.len() != 32 {
            return Err(format!("成员 {account_id} 公钥长度不正确"));
        }
        let env = seal_to(pk, &item_key, item_id.as_bytes())?;
        let id_bytes = account_id.as_bytes();
        if id_bytes.len() > 255 {
            return Err("accountId 过长".into());
        }
        wrapped.push(id_bytes.len() as u8);
        wrapped.extend_from_slice(id_bytes);
        wrapped.extend_from_slice(&(env.len() as u32).to_be_bytes());
        wrapped.extend_from_slice(&env);
    }
    Ok(SealedItem {
        wrapped_key: b64_encode(&wrapped),
        nonce: b64_encode(&sealed[..12]),
        ciphertext: b64_encode(&sealed[12..]),
    })
}

pub fn open_item_envelopes(
    own_enc_secret: &[u8; 32],
    own_account_id: &str,
    item_id: &str,
    item_type: &str,
    wrapped_key_b64: &str,
    nonce_b64: &str,
    ciphertext_b64: &str,
) -> Result<String, String> {
    let wrapped = b64_decode(wrapped_key_b64)?;
    if wrapped.len() < 8 || &wrapped[..4] != ITEM_ENVELOPE_MAGIC {
        return Err("不是成员封装格式".into());
    }
    let count = u32::from_be_bytes(wrapped[4..8].try_into().unwrap()) as usize;
    let mut offset = 8usize;
    let mut own_env: Option<Vec<u8>> = None;
    for _ in 0..count {
        if offset >= wrapped.len() {
            return Err("封装数据损坏".into());
        }
        let id_len = wrapped[offset] as usize;
        offset += 1;
        if offset + id_len + 4 > wrapped.len() {
            return Err("封装数据损坏".into());
        }
        let account_id = std::str::from_utf8(&wrapped[offset..offset + id_len])
            .map_err(|_| "封装账号不是 UTF-8".to_string())?;
        offset += id_len;
        let env_len = u32::from_be_bytes(wrapped[offset..offset + 4].try_into().unwrap()) as usize;
        offset += 4;
        if offset + env_len > wrapped.len() {
            return Err("封装数据损坏".into());
        }
        if account_id == own_account_id {
            own_env = Some(wrapped[offset..offset + env_len].to_vec());
        }
        offset += env_len;
    }
    let env = own_env.ok_or_else(|| "当前账号不在读取权限成员内".to_string())?;
    let key_bytes = open_from(own_enc_secret, &env, item_id.as_bytes())?;
    let item_key: [u8; 32] = key_bytes
        .try_into()
        .map_err(|_| "条目密钥长度不正确".to_string())?;
    let nonce = b64_decode(nonce_b64)?;
    let ciphertext = b64_decode(ciphertext_b64)?;
    let mut joined = Vec::with_capacity(nonce.len() + ciphertext.len());
    joined.extend_from_slice(&nonce);
    joined.extend_from_slice(&ciphertext);
    let plaintext = aes_decrypt(&item_key, &joined, &item_aad(item_id, item_type))?;
    String::from_utf8(plaintext).map_err(|_| "明文不是合法 UTF-8".to_string())
}

// -------------------------------------------------------------------- vault

/// 组织子密钥：hkdf(OMK, "yunji/org/{tag}/v1")
pub fn subkey(omk: &[u8], tag: &str) -> Result<[u8; 32], String> {
    hkdf32(omk, &format!("yunji/org/{tag}/v1"))
}

/// 附件加密：key = subkey("blob")，AAD = blob_id。
pub fn seal_blob(omk_b64: &str, blob_id: &str, data: &[u8]) -> Result<Vec<u8>, String> {
    let omk = b64_decode(omk_b64)?;
    let key = subkey(&omk, "blob")?;
    aes_encrypt(&key, data, blob_id.as_bytes())
}

pub fn open_blob(omk_b64: &str, blob_id: &str, sealed: &[u8]) -> Result<Vec<u8>, String> {
    let omk = b64_decode(omk_b64)?;
    let key = subkey(&omk, "blob")?;
    aes_decrypt(&key, sealed, blob_id.as_bytes())
}

pub const BLOB_CHUNK_MAGIC: &[u8; 4] = b"YJC1";
pub const BLOB_CHUNK_SIZE: usize = 4 * 1024 * 1024;
pub const BLOB_CHUNK_TAG_LEN: usize = 12 + 16;

/// 解密单个分块（用于流式按需解密）。
pub fn decrypt_blob_chunk(
    omk_b64: &str,
    blob_id: &str,
    index: u32,
    sealed: &[u8],
) -> Result<Vec<u8>, String> {
    let omk = b64_decode(omk_b64)?;
    let key = subkey(&omk, "blob")?;
    aes_decrypt(&key, sealed, &blob_chunk_aad(blob_id, index))
}

fn blob_chunk_aad(blob_id: &str, index: u32) -> Vec<u8> {
    format!("{blob_id}#chunk#{index}").into_bytes()
}

/// 分块附件加密：4 MiB 明文一块，每块独立 AES-256-GCM（随机 nonce + tag），
/// AAD 绑定 blob_id 与块序号。密文头部含 4 字节魔数，便于后续流式下载解密。
pub fn seal_blob_chunked(omk_b64: &str, blob_id: &str, data: &[u8]) -> Result<Vec<u8>, String> {
    let omk = b64_decode(omk_b64)?;
    let key = subkey(&omk, "blob")?;
    let mut out = Vec::with_capacity(4 + data.len() + 32 * 2);
    out.extend_from_slice(BLOB_CHUNK_MAGIC);
    if data.is_empty() {
        out.extend_from_slice(&aes_encrypt(&key, &[], &blob_chunk_aad(blob_id, 0))?);
        return Ok(out);
    }
    for (index, chunk) in data.chunks(BLOB_CHUNK_SIZE).enumerate() {
        let sealed = aes_encrypt(&key, chunk, &blob_chunk_aad(blob_id, index as u32))?;
        out.extend_from_slice(&sealed);
    }
    Ok(out)
}

pub fn open_blob_chunked(omk_b64: &str, blob_id: &str, sealed: &[u8]) -> Result<Vec<u8>, String> {
    if sealed.len() < 4 || &sealed[..4] != BLOB_CHUNK_MAGIC {
        return Err("不是分块加密格式".into());
    }
    let body = &sealed[4..];
    let mut out = Vec::with_capacity(body.len());
    let mut offset = 0usize;
    let mut index = 0u32;
    while offset < body.len() {
        let remaining = body.len() - offset;
        let take = if remaining > BLOB_CHUNK_SIZE + BLOB_CHUNK_TAG_LEN {
            BLOB_CHUNK_SIZE + BLOB_CHUNK_TAG_LEN
        } else {
            remaining
        };
        if take < BLOB_CHUNK_TAG_LEN {
            return Err("分块密文长度损坏".into());
        }
        let plain = decrypt_blob_chunk(omk_b64, blob_id, index, &body[offset..offset + take])?;
        out.extend_from_slice(&plain);
        offset += take;
        index += 1;
    }
    Ok(out)
}

/// 本地库字段加密（vault key 派生自体身份串）。
pub fn seal_local(vault_key: &[u8], plaintext: &[u8]) -> Result<String, String> {
    Ok(b64_encode(&aes_encrypt(vault_key, plaintext, b"yunji-local")?))
}

pub fn open_local(vault_key: &[u8], sealed: &str) -> Result<Vec<u8>, String> {
    aes_decrypt(vault_key, &b64_decode(sealed)?, b"yunji-local")
}

pub fn random_key_b64() -> String {
    b64_encode(&random_bytes::<32>())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn vectors() -> serde_json::Value {
        serde_json::from_str(include_str!(concat!(
            env!("CARGO_MANIFEST_DIR"),
            "/../../docs/test-vectors.json"
        )))
        .expect("测试向量 JSON 解析失败")
    }

    fn hex_to_bytes(hex: &str) -> Vec<u8> {
        (0..hex.len())
            .step_by(2)
            .map(|i| u8::from_str_radix(&hex[i..i + 2], 16).unwrap())
            .collect()
    }

    #[test]
    fn parity_with_server_vectors() {
        let v = vectors();
        let seed: [u8; 32] = hex_to_bytes(v["seedHex"].as_str().unwrap()).try_into().unwrap();
        let keys = derive(seed).unwrap();

        assert_eq!(encode_identity(&seed), v["identity"].as_str().unwrap());
        assert_eq!(keys.account_id(), v["accountId"].as_str().unwrap());
        assert_eq!(b64_encode(&keys.sign_public), v["signPublicKey"].as_str().unwrap());
        assert_eq!(b64_encode(&keys.enc_public), v["encPublicKey"].as_str().unwrap());
        assert_eq!(b64_encode(&keys.vault_key), v["vaultKey"].as_str().unwrap());

        // Ed25519 签名是确定性的：同一消息必须得到同一签名
        let signature = sign_auth(
            &keys,
            v["challengeId"].as_str().unwrap(),
            v["nonce"].as_str().unwrap(),
        );
        assert_eq!(signature, v["authSignature"].as_str().unwrap());

        let decoded = decode_identity(v["identity"].as_str().unwrap()).unwrap();
        assert_eq!(decoded, seed);
    }

    #[test]
    fn invite_roundtrip_and_tamper_detection() {
        let omk = random_key_b64();
        let org_id = uuid::Uuid::new_v4().to_string();
        let invite_id = uuid::Uuid::new_v4().to_string();

        let inv = create_invite(&org_id, &omk, &invite_id, 3, 1_795_000_000).unwrap();
        assert!(inv.invite_string.starts_with("yji1."));

        let parsed = parse_invite(&inv.invite_string).unwrap();
        assert_eq!(parsed.org_id, org_id);
        assert_eq!(parsed.omk, omk);
        assert_eq!(parsed.invite_id, invite_id);
        assert_eq!(parsed.key_version, 3);
        assert_eq!(parsed.expires_at, 1_795_000_000);
        assert_eq!(parsed.secret_hash, inv.secret_hash);

        // 改动密文段任意字符必须解析失败
        let mut parts: Vec<String> = inv.invite_string.split('.').map(|s| s.to_string()).collect();
        let mut blob = parts[3].chars().collect::<Vec<_>>();
        blob[10] = if blob[10] == 'a' { 'b' } else { 'a' };
        parts[3] = blob.into_iter().collect();
        assert!(parse_invite(&parts.join(".")).is_err());
    }

    #[test]
    fn item_seal_open_roundtrip() {
        let omk = random_key_b64();
        let item_id = uuid::Uuid::new_v4().to_string();
        let payload = r#"{"title":"买菜","items":[{"text":"西红柿","done":false}]}"#;

        let sealed = seal_item(&omk, &item_id, "todo", payload.as_bytes()).unwrap();
        let opened = open_item(&omk, &item_id, "todo", &sealed.wrapped_key, &sealed.nonce, &sealed.ciphertext).unwrap();
        assert_eq!(opened, payload);

        // 类型作为 AAD：改用 note 解密必须失败
        assert!(open_item(&omk, &item_id, "note", &sealed.wrapped_key, &sealed.nonce, &sealed.ciphertext).is_err());
        // 换条目 ID 必须失败
        let other = uuid::Uuid::new_v4().to_string();
        assert!(open_item(&omk, &other, "todo", &sealed.wrapped_key, &sealed.nonce, &sealed.ciphertext).is_err());
        // 错误 OMK 必须失败
        let wrong = random_key_b64();
        assert!(open_item(&wrong, &item_id, "todo", &sealed.wrapped_key, &sealed.nonce, &sealed.ciphertext).is_err());
    }

    #[test]
    fn item_envelopes_allow_only_authorized_members() {
        let (alice, _) = generate_identity().unwrap();
        let (bob, _) = generate_identity().unwrap();
        let (eve, eve_id) = generate_identity().unwrap();
        let item_id = uuid::Uuid::new_v4().to_string();
        let payload = r#"{"title":"机密"}"#;
        let recipients = vec![
            ("alice".to_string(), alice.enc_public.to_vec()),
            ("bob".to_string(), bob.enc_public.to_vec()),
        ];
        let sealed = seal_item_envelopes(&item_id, "note", payload.as_bytes(), &recipients).unwrap();
        assert!(sealed.wrapped_key.len() > 32);
        assert_eq!(
            open_item_envelopes(&alice.enc_secret, "alice", &item_id, "note", &sealed.wrapped_key, &sealed.nonce, &sealed.ciphertext).unwrap(),
            payload
        );
        assert_eq!(
            open_item_envelopes(&bob.enc_secret, "bob", &item_id, "note", &sealed.wrapped_key, &sealed.nonce, &sealed.ciphertext).unwrap(),
            payload
        );
        assert!(open_item_envelopes(&eve.enc_secret, "eve", &item_id, "note", &sealed.wrapped_key, &sealed.nonce, &sealed.ciphertext).is_err());
        assert!(open_item_envelopes(&eve.enc_secret, &eve_id, &item_id, "note", &sealed.wrapped_key, &sealed.nonce, &sealed.ciphertext).is_err());
        assert!(open_item_envelopes(&alice.enc_secret, "alice", &item_id, "note", "AAAA", &sealed.nonce, &sealed.ciphertext).is_err());
    }

    #[test]
    fn identity_rejects_tampering() {
        let (_, identity) = generate_identity().unwrap();
        let mut chars: Vec<char> = identity.chars().collect();
        let last = chars.len() - 2;
        chars[last] = if chars[last] == 'a' { 'b' } else { 'a' };
        let tampered: String = chars.into_iter().collect();
        assert!(decode_identity(&tampered).is_err());
    }

    #[test]
    fn chunked_blob_roundtrip_multichunk_and_tamper() {
        let root = random_key_b64();
        let blob_id = uuid::Uuid::new_v4().to_string();
        let mut data = vec![0u8; BLOB_CHUNK_SIZE + 123];
        for (i, b) in data.iter_mut().enumerate() {
            *b = (i % 251) as u8;
        }
        let sealed = seal_blob_chunked(&root, &blob_id, &data).unwrap();
        assert_eq!(&sealed[..4], BLOB_CHUNK_MAGIC);
        assert_eq!(open_blob_chunked(&root, &blob_id, &sealed).unwrap(), data);

        let empty = seal_blob_chunked(&root, &blob_id, &[]).unwrap();
        assert_eq!(open_blob_chunked(&root, &blob_id, &empty).unwrap(), Vec::<u8>::new());

        let mut tampered = sealed.clone();
        tampered[10] ^= 0xff;
        assert!(open_blob_chunked(&root, &blob_id, &tampered).is_err());
        let other_id = uuid::Uuid::new_v4().to_string();
        assert!(open_blob_chunked(&root, &other_id, &sealed).is_err());
        assert!(open_blob_chunked(&root, &blob_id, b"legacy-ciphertext").is_err());
    }

    #[test]
    fn local_vault_roundtrip() {
        let keys = derive([7u8; 32]).unwrap();
        let sealed = seal_local(&keys.vault_key, b"hello local").unwrap();
        assert_eq!(open_local(&keys.vault_key, &sealed).unwrap(), b"hello local");
        assert!(open_local(&[9u8; 32], &sealed).is_err());
    }
}

// ------------------------------------------------------------------ selfbox

/// 把自己的组织密钥封装给自己的身份公钥（换设备时由服务端搬运）。
/// 输出：ephemeral_pk(32) || nonce(12) || ciphertext+tag
pub fn seal_to(recipient_pk: &[u8], plaintext: &[u8], aad: &[u8]) -> Result<Vec<u8>, String> {
    let pk: [u8; 32] = recipient_pk.try_into().map_err(|_| "接收方公钥必须是 32 字节".to_string())?;
    let ephemeral = StaticSecret::from(random_bytes::<32>());
    let ephemeral_pk = XPublicKey::from(&ephemeral);
    let shared = ephemeral.diffie_hellman(&XPublicKey::from(pk));
    let key = hkdf32(shared.as_bytes(), "yunji/selfbox/v1")?;
    let sealed = aes_encrypt(&key, plaintext, aad)?;

    let mut out = Vec::with_capacity(32 + sealed.len());
    out.extend_from_slice(ephemeral_pk.as_bytes());
    out.extend_from_slice(&sealed);
    Ok(out)
}

pub fn open_from(enc_secret: &[u8; 32], data: &[u8], aad: &[u8]) -> Result<Vec<u8>, String> {
    if data.len() < 32 + 12 + 16 {
        return Err("密封盒长度不正确".into());
    }
    let pk: [u8; 32] = data[..32].try_into().unwrap();
    let ephemeral_pk = XPublicKey::from(pk);
    let secret = StaticSecret::from(*enc_secret);
    let shared = secret.diffie_hellman(&ephemeral_pk);
    let key = hkdf32(shared.as_bytes(), "yunji/selfbox/v1")?;
    aes_decrypt(&key, &data[32..], aad)
}

#[cfg(test)]
mod selfbox_tests {
    use super::*;

    #[test]
    fn selfbox_roundtrip() {
        let (keys, _) = generate_identity().unwrap();
        let omk = random_key_b64();
        let aad = b"org-uuid";

        let sealed = seal_to(&keys.enc_public, omk.as_bytes(), aad).unwrap();
        assert_eq!(open_from(&keys.enc_secret, &sealed, aad).unwrap(), omk.as_bytes());

        // 别的身份解不开
        let (other, _) = generate_identity().unwrap();
        assert!(open_from(&other.enc_secret, &sealed, aad).is_err());
        // AAD 不匹配解不开
        assert!(open_from(&keys.enc_secret, &sealed, b"other-org").is_err());
    }
}


// ------------------------------------------------------------------- lock

pub const LOCK_VERSION: u8 = 0x02;

pub fn derive_kek(password: &str, salt: &[u8]) -> Result<[u8; 32], String> {
    let params = argon2::Params::new(64 * 1024, 3, 1, Some(32))
        .map_err(|e| format!("Argon2 参数错误: {e}"))?;
    let argon = argon2::Argon2::new(argon2::Algorithm::Argon2id, argon2::Version::V0x13, params);
    let mut out = [0u8; 32];
    argon
        .hash_password_into(password.as_bytes(), salt, &mut out)
        .map_err(|e| format!("派生密钥失败: {e}"))?;
    Ok(out)
}

/// 生成密码锁：0x02 || salt(16) || AES-GCM(KEK, item_key, aad=item_id)
pub fn lock_wrap(password: &str, item_id: &str) -> Result<(Vec<u8>, [u8; 32]), String> {
    let item_key = random_bytes::<32>();
    let wrap = rewrap_item_key(password, item_id, &item_key)?;
    Ok((wrap, item_key))
}

/// 用新密码重新包裹已有 item_key（改密码时复用密钥，避免重加密内容）。
pub fn rewrap_item_key(password: &str, item_id: &str, item_key: &[u8; 32]) -> Result<Vec<u8>, String> {
    let salt = random_bytes::<16>();
    let kek = derive_kek(password, &salt)?;
    let sealed = aes_encrypt(&kek, item_key, item_id.as_bytes())?;

    let mut out = Vec::with_capacity(1 + 16 + sealed.len());
    out.push(LOCK_VERSION);
    out.extend_from_slice(&salt);
    out.extend_from_slice(&sealed);
    Ok(out)
}

/// 用指定条目密钥加密载荷，返回 (nonce_b64, ciphertext_b64)。
pub fn seal_with_key(
    item_key: &[u8; 32],
    item_id: &str,
    item_type: &str,
    plaintext: &[u8],
) -> Result<(String, String), String> {
    let sealed = aes_encrypt(item_key, plaintext, &item_aad(item_id, item_type))?;
    Ok((b64_encode(&sealed[..12]), b64_encode(&sealed[12..])))
}

pub fn unlock_wrap(password: &str, item_id: &str, wrap: &[u8]) -> Result<[u8; 32], String> {
    if wrap.len() != 1 + 16 + 12 + 32 + 16 || wrap[0] != LOCK_VERSION {
        return Err("该条目不是密码锁定格式".into());
    }
    let salt = &wrap[1..17];
    let kek = derive_kek(password, salt)?;
    let plain = aes_decrypt(&kek, &wrap[17..], item_id.as_bytes()).map_err(|_| "密码错误".to_string())?;
    plain.try_into().map_err(|_| "密钥长度不正确".to_string())
}

pub fn is_locked_wrap(wrap: &[u8]) -> bool {
    // v1 包裹固定 60 字节；v2 固定 77 字节，长度可以排除误判
    wrap.len() == 1 + 16 + 12 + 32 + 16 && wrap[0] == LOCK_VERSION
}

/// 本地锁定载荷：p2 = 用条目密钥加密；r2 = 直接缓存的远端密文
pub fn seal_locked(item_key: &[u8; 32], item_id: &str, plaintext: &[u8]) -> Result<String, String> {
    let aad = format!("yunji-locked:{item_id}");
    let sealed = aes_encrypt(item_key, plaintext, aad.as_bytes())?;
    Ok(format!("p2:{}", b64_encode(&sealed)))
}

pub fn open_locked(item_key: &[u8; 32], item_id: &str, item_type: &str, payload: &str) -> Result<Vec<u8>, String> {
    if let Some(rest) = payload.strip_prefix("p2:") {
        let aad = format!("yunji-locked:{item_id}");
        return aes_decrypt(item_key, &b64_decode(rest)?, aad.as_bytes());
    }
    if let Some(rest) = payload.strip_prefix("r2:") {
        let (nonce_b64, ct_b64) = rest.split_once(':').ok_or_else(|| "锁定数据损坏".to_string())?;
        let mut joined = b64_decode(nonce_b64)?;
        joined.extend_from_slice(&b64_decode(ct_b64)?);
        return aes_decrypt(item_key, &joined, &item_aad(item_id, item_type));
    }
    Err("不是锁定的载荷".to_string())
}

// ------------------------------------------------------------------- audit

/// 审计记录：HKDF(root, "yunji/audit/v1")，AAD = item_id。
pub fn seal_audit(root_b64: &str, item_id: &str, text: &[u8]) -> Result<Vec<u8>, String> {
    let root = b64_decode(root_b64)?;
    let key = hkdf32(&root, "yunji/audit/v1")?;
    aes_encrypt(&key, text, item_id.as_bytes())
}

/// 评论：用 OMK/personal 派生的独立子密钥，AAD 绑定 item_id。
pub fn seal_comment(root_b64: &str, item_id: &str, text: &[u8]) -> Result<Vec<u8>, String> {
    let root = b64_decode(root_b64)?;
    let key = hkdf32(&root, "yunji/comment/v1")?;
    aes_encrypt(&key, text, item_id.as_bytes())
}

pub fn open_comment(root_b64: &str, item_id: &str, data: &[u8]) -> Result<Vec<u8>, String> {
    let root = b64_decode(root_b64)?;
    let key = hkdf32(&root, "yunji/comment/v1")?;
    aes_decrypt(&key, data, item_id.as_bytes())
}

pub fn open_audit(root_b64: &str, item_id: &str, data: &[u8]) -> Result<Vec<u8>, String> {
    let root = b64_decode(root_b64)?;
    let key = hkdf32(&root, "yunji/audit/v1")?;
    aes_decrypt(&key, data, item_id.as_bytes())
}

// ------------------------------------------------------- portable backup

pub const BACKUP_VERSION: u8 = 0x01;

/// 可移植备份：密码加密（与身份无关），任何人拿到文件+密码都能恢复。
/// 格式：0x01 || salt(16) || AES-GCM(Argon2id(密码,salt), aad="yunji-backup")
pub fn seal_backup(password: &str, plaintext: &[u8]) -> Result<Vec<u8>, String> {
    let salt = random_bytes::<16>();
    let kek = derive_kek(password, &salt)?;
    let sealed = aes_encrypt(&kek, plaintext, b"yunji-backup")?;

    let mut out = Vec::with_capacity(1 + 16 + sealed.len());
    out.push(BACKUP_VERSION);
    out.extend_from_slice(&salt);
    out.extend_from_slice(&sealed);
    Ok(out)
}

pub fn open_backup(password: &str, data: &[u8]) -> Result<Vec<u8>, String> {
    if data.len() < 1 + 16 + 12 + 16 || data[0] != BACKUP_VERSION {
        return Err("不是有效的组织备份文件".into());
    }
    let salt = &data[1..17];
    let kek = derive_kek(password, salt)?;
    aes_decrypt(&kek, &data[17..], b"yunji-backup").map_err(|_| "备份密码错误".to_string())
}

// ----------------------------------------------------------------- archive

/// 组织归档：AES-256-GCM(HKDF(OMK, "yunji/archive/v1"), aad = org_id)。
pub fn archive_seal(omk_b64: &str, org_id: &str, plaintext: &[u8]) -> Result<Vec<u8>, String> {
    let omk = b64_decode(omk_b64)?;
    let key = hkdf32(&omk, "yunji/archive/v1")?;
    aes_encrypt(&key, plaintext, org_id.as_bytes())
}

pub fn archive_open(omk_b64: &str, org_id: &str, sealed: &[u8]) -> Result<Vec<u8>, String> {
    let omk = b64_decode(omk_b64)?;
    let key = hkdf32(&omk, "yunji/archive/v1")?;
    aes_decrypt(&key, sealed, org_id.as_bytes())
}

#[cfg(test)]
mod private_and_archive_tests {
    use super::*;

    #[test]
    fn personal_item_only_opens_with_owner_key() {
        let (owner, _) = generate_identity().unwrap();
        let (other, _) = generate_identity().unwrap();
        let item_id = uuid::Uuid::new_v4().to_string();
        let root = b64_encode(&owner.personal_key);

        let sealed = seal_item(&root, &item_id, "note", b"secret note").unwrap();
        assert_eq!(
            open_item(&root, &item_id, "note", &sealed.wrapped_key, &sealed.nonce, &sealed.ciphertext).unwrap(),
            "secret note"
        );

        let other_root = b64_encode(&other.personal_key);
        assert!(open_item(
            &other_root,
            &item_id,
            "note",
            &sealed.wrapped_key,
            &sealed.nonce,
            &sealed.ciphertext
        )
        .is_err());
    }

    #[test]
    fn archive_roundtrip_binds_org_id() {
        let (keys, _) = generate_identity().unwrap();
        let root = b64_encode(&keys.personal_key);
        let org = uuid::Uuid::new_v4().to_string();

        let sealed = archive_seal(&root, &org, br#"{"items":[]}"#).unwrap();
        assert_eq!(archive_open(&root, &org, &sealed).unwrap(), br#"{"items":[]}"#);

        // 换组织 ID 作为 AAD 必须失败
        let other_org = uuid::Uuid::new_v4().to_string();
        assert!(archive_open(&root, &other_org, &sealed).is_err());
    }
}

#[cfg(test)]
mod lock_tests {
    use super::*;

    #[test]
    fn password_lock_roundtrip_and_errors() {
        let item_id = uuid::Uuid::new_v4().to_string();
        let (wrap, key) = lock_wrap("correct horse", &item_id).unwrap();
        assert!(is_locked_wrap(&wrap));

        assert_eq!(unlock_wrap("correct horse", &item_id, &wrap).unwrap(), key);
        assert!(unlock_wrap("wrong password", &item_id, &wrap).is_err());

        // AAD 绑定 item_id：换条目解不开
        let other_id = uuid::Uuid::new_v4().to_string();
        assert!(unlock_wrap("correct horse", &other_id, &wrap).is_err());

        let sealed = seal_locked(&key, &item_id, b"secret body").unwrap();
        assert_eq!(open_locked(&key, &item_id, "note", &sealed).unwrap(), b"secret body");
        assert!(open_locked(&key, &other_id, "note", &sealed).is_err());
    }

    #[test]
    fn rewrap_changes_password_without_changing_key() {
        let item_id = uuid::Uuid::new_v4().to_string();
        let (wrap, key) = lock_wrap("old-password", &item_id).unwrap();
        let new_wrap = rewrap_item_key("new-password", &item_id, &key).unwrap();

        assert!(unlock_wrap("old-password", &item_id, &new_wrap).is_err());
        assert_eq!(unlock_wrap("new-password", &item_id, &new_wrap).unwrap(), key);
        assert_eq!(unlock_wrap("old-password", &item_id, &wrap).unwrap(), key);
    }

    #[test]
    fn remote_locked_payload_decrypts_with_item_key() {
        let root = random_key_b64();
        let item_id = uuid::Uuid::new_v4().to_string();
        // 模拟另一台设备用 item_key 加密的远端载荷（r2 缓存格式）
        let key: [u8; 32] = serialized_key(&root);
        let sealed = aes_encrypt(&key, b"remote body", &item_aad(&item_id, "note")).unwrap();
        let payload = format!("r2:{}:{}", b64_encode(&sealed[..12]), b64_encode(&sealed[12..]));
        assert_eq!(open_locked(&key, &item_id, "note", &payload).unwrap(), b"remote body");
    }

    fn serialized_key(root_b64: &str) -> [u8; 32] {
        let bytes = b64_decode(root_b64).unwrap();
        bytes.try_into().unwrap()
    }
}


#[cfg(test)]
mod backup_tests {
    use super::*;

    #[test]
    fn portable_backup_roundtrip() {
        let sealed = seal_backup("backup-pass-123", b"{\"items\":[]}").unwrap();
        assert_eq!(open_backup("backup-pass-123", &sealed).unwrap(), b"{\"items\":[]}");
        assert!(open_backup("wrong-pass", &sealed).is_err());
        assert!(open_backup("backup-pass-123", b"garbage").is_err());
    }
}
