//! Knot 密码学核心（与 server/src/Knot.Core 保持逐字节一致）。
//!
//! 身份串：knot1 + Base58(0x01 || seed(32) || CRC32(seed).to_be_bytes())
//! 派生：HKDF-SHA256(seed, info="knot/sign/ed25519/v1" | "knot/enc/x25519/v1" | "knot/vault/v1")
//! 条目：AES-256-GCM(item_key)，item_key 由 OMK 派生的 wrap key 包裹。

use aes_gcm::aead::{Aead, KeyInit, Payload};
use aes_gcm::{Aes256Gcm, Nonce};
use ed25519_dalek::{Signer, SigningKey};
use hkdf::Hkdf;
use rand::rngs::OsRng;
use rand::RngCore;
use sha2::Sha256;
use x25519_dalek::{PublicKey as XPublicKey, StaticSecret};

pub const IDENTITY_PREFIX: &str = "knot1";
pub const INVITE_PREFIX: &str = "kni1";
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
    let sign_seed = hkdf32(&seed, "knot/sign/ed25519/v1")?;
    let enc_secret = hkdf32(&seed, "knot/enc/x25519/v1")?;
    let vault_key = hkdf32(&seed, "knot/vault/v1")?;
    let personal_key = hkdf32(&seed, "knot/personal/v1")?;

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
        .ok_or_else(|| "身份串必须以 knot1 开头".to_string())?;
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

/// 登录签名原文：knot-auth-v1\n{challengeId}\n{base64(nonce)}
pub fn sign_auth(keys: &Keys, challenge_id: &str, nonce_b64: &str) -> String {
    let message = format!("knot-auth-v1\n{challenge_id}\n{nonce_b64}");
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
    let key = hkdf32(&secret, "knot/invite/v1")?;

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

    let key = hkdf32(&secret, "knot/invite/v1")?;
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
    let wrap_key = hkdf32(&omk, "knot/org/wrap/v1")?;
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
    let wrap_key = hkdf32(&omk, "knot/org/wrap/v1")?;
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

// -------------------------------------------------------------------- vault

/// 组织子密钥：hkdf(OMK, "knot/org/{tag}/v1")
pub fn subkey(omk: &[u8], tag: &str) -> Result<[u8; 32], String> {
    hkdf32(omk, &format!("knot/org/{tag}/v1"))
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

/// 本地库字段加密（vault key 派生自体身份串）。
pub fn seal_local(vault_key: &[u8], plaintext: &[u8]) -> Result<String, String> {
    Ok(b64_encode(&aes_encrypt(vault_key, plaintext, b"knot-local")?))
}

pub fn open_local(vault_key: &[u8], sealed: &str) -> Result<Vec<u8>, String> {
    aes_decrypt(vault_key, &b64_decode(sealed)?, b"knot-local")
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
        assert!(inv.invite_string.starts_with("kni1."));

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
    fn identity_rejects_tampering() {
        let (_, identity) = generate_identity().unwrap();
        let mut chars: Vec<char> = identity.chars().collect();
        let last = chars.len() - 2;
        chars[last] = if chars[last] == 'a' { 'b' } else { 'a' };
        let tampered: String = chars.into_iter().collect();
        assert!(decode_identity(&tampered).is_err());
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
    let key = hkdf32(shared.as_bytes(), "knot/selfbox/v1")?;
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
    let key = hkdf32(shared.as_bytes(), "knot/selfbox/v1")?;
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


// ------------------------------------------------------------------- audit

/// 审计记录：HKDF(root, "knot/audit/v1")，AAD = item_id。
pub fn seal_audit(root_b64: &str, item_id: &str, text: &[u8]) -> Result<Vec<u8>, String> {
    let root = b64_decode(root_b64)?;
    let key = hkdf32(&root, "knot/audit/v1")?;
    aes_encrypt(&key, text, item_id.as_bytes())
}

pub fn open_audit(root_b64: &str, item_id: &str, data: &[u8]) -> Result<Vec<u8>, String> {
    let root = b64_decode(root_b64)?;
    let key = hkdf32(&root, "knot/audit/v1")?;
    aes_decrypt(&key, data, item_id.as_bytes())
}

// ----------------------------------------------------------------- archive

/// 组织归档：AES-256-GCM(HKDF(OMK, "knot/archive/v1"), aad = org_id)。
pub fn archive_seal(omk_b64: &str, org_id: &str, plaintext: &[u8]) -> Result<Vec<u8>, String> {
    let omk = b64_decode(omk_b64)?;
    let key = hkdf32(&omk, "knot/archive/v1")?;
    aes_encrypt(&key, plaintext, org_id.as_bytes())
}

pub fn archive_open(omk_b64: &str, org_id: &str, sealed: &[u8]) -> Result<Vec<u8>, String> {
    let omk = b64_decode(omk_b64)?;
    let key = hkdf32(&omk, "knot/archive/v1")?;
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
