//! The server's P-256 key and the `identify` signature check (§4.2).

use crate::ids;
use p256::ecdsa::signature::Verifier;
use p256::ecdsa::{Signature, SigningKey, VerifyingKey};
use std::fs;
use std::io::Write;
use std::path::Path;

/// Domain prefix of the `identify` signature.
pub const IDENTIFY_DOMAIN: &[u8] = b"tfnet1/identify";
/// Domain prefix of `welcome.proof` (§4.1).
pub const SERVER_DOMAIN: &[u8] = b"tfnet1/server";

pub struct ServerKey {
    signing: SigningKey,
    pub public: [u8; 65],
    pub server_id: String,
    pub server_id_bytes: [u8; 16],
}

impl ServerKey {
    /// `welcome.proof` (§4.1): ECDSA P-256 / SHA-256, IEEE P1363, over
    /// "tfnet1/server" ‖ nonce ‖ SHA-256(ws URL). RFC 6979 nonces, so the same input signs the same.
    pub fn server_proof(&self, nonce: &[u8], ws_url: &str) -> [u8; 64] {
        use p256::ecdsa::signature::Signer;
        let signature: Signature = self.signing.sign(&server_proof_bytes(nonce, ws_url));
        signature.to_bytes().into()
    }
}

/// The bytes `welcome.proof` signs.
pub fn server_proof_bytes(nonce: &[u8], ws_url: &str) -> Vec<u8> {
    let mut signed = SERVER_DOMAIN.to_vec();
    signed.extend_from_slice(nonce);
    signed.extend_from_slice(&ids::sha256(&[ws_url.as_bytes()]));
    signed
}

/// Checks a `welcome.proof` the way a client does: `key` (65 bytes) signed the proof bytes.
pub fn verify_server_proof(key: &[u8], nonce: &[u8], ws_url: &str, proof: &[u8]) -> bool {
    let (Ok(verifying), Ok(signature)) = (VerifyingKey::from_sec1_bytes(key), Signature::from_slice(proof)) else {
        return false;
    };
    key.len() == 65 && verifying.verify(&server_proof_bytes(nonce, ws_url), &signature).is_ok()
}

/// Loads the key file (32-byte secret scalar in hex), or creates it with mode 0600 on first start.
/// An existing file readable or writable by group or others is refused: the key proves the server.
pub fn load_or_create(path: &Path) -> Result<ServerKey, String> {
    let signing = if path.exists() {
        check_private(path)?;
        let text = fs::read_to_string(path).map_err(|e| format!("key file {}: {e}", path.display()))?;
        let bytes = decode_hex(text.trim()).ok_or_else(|| format!("key file {}: not 64 hex digits", path.display()))?;
        SigningKey::from_slice(&bytes).map_err(|_| format!("key file {}: not a P-256 secret", path.display()))?
    } else {
        let signing = SigningKey::random(&mut rand::rngs::OsRng);
        if let Some(dir) = path.parent().filter(|d| !d.as_os_str().is_empty()) {
            fs::create_dir_all(dir).map_err(|e| format!("key dir {}: {e}", dir.display()))?;
        }
        write_private(path, ids::hex(&signing.to_bytes()).as_bytes())
            .map_err(|e| format!("key file {}: {e}", path.display()))?;
        signing
    };
    Ok(from_signing(&signing))
}

#[cfg(unix)]
fn check_private(path: &Path) -> Result<(), String> {
    use std::os::unix::fs::PermissionsExt;
    let mode = fs::metadata(path).map_err(|e| format!("key file {}: {e}", path.display()))?.permissions().mode();
    if mode & 0o077 != 0 {
        return Err(format!(
            "key file {}: mode {:o} lets group or others read it; run chmod 600 on it",
            path.display(),
            mode & 0o777
        ));
    }
    Ok(())
}

#[cfg(not(unix))]
fn check_private(_path: &Path) -> Result<(), String> {
    Ok(())
}

fn from_signing(signing: &SigningKey) -> ServerKey {
    let point = signing.verifying_key().to_encoded_point(false);
    let mut public = [0u8; 65];
    public.copy_from_slice(point.as_bytes());
    let digest = ids::sha256(&[&public]);
    let mut server_id_bytes = [0u8; 16];
    server_id_bytes.copy_from_slice(&digest[..16]);
    ServerKey { signing: signing.clone(), public, server_id: ids::hex(&server_id_bytes), server_id_bytes }
}

#[cfg(unix)]
fn write_private(path: &Path, data: &[u8]) -> std::io::Result<()> {
    use std::os::unix::fs::OpenOptionsExt;
    let mut f = fs::OpenOptions::new().write(true).create_new(true).mode(0o600).open(path)?;
    f.write_all(data)?;
    f.sync_all()
}

#[cfg(not(unix))]
fn write_private(path: &Path, data: &[u8]) -> std::io::Result<()> {
    let mut f = fs::OpenOptions::new().write(true).create_new(true).open(path)?;
    f.write_all(data)?;
    f.sync_all()
}

fn decode_hex(text: &str) -> Option<Vec<u8>> {
    if text.len() % 2 != 0 {
        return None;
    }
    (0..text.len()).step_by(2).map(|i| u8::from_str_radix(text.get(i..i + 2)?, 16).ok()).collect()
}

/// Verifies an `identify` signature and returns the `player_id` it proves.
/// `key` is the 65-byte uncompressed point, `signature` the 64-byte IEEE P1363 form.
pub fn verify_identify(server_id: &[u8; 16], challenge: &[u8], key: &[u8], signature: &[u8]) -> Option<String> {
    if key.len() != 65 || key[0] != 0x04 || signature.len() != 64 {
        return None;
    }
    let verifying = VerifyingKey::from_sec1_bytes(key).ok()?;
    let signature = Signature::from_slice(signature).ok()?;
    let mut message = Vec::with_capacity(IDENTIFY_DOMAIN.len() + 16 + challenge.len());
    message.extend_from_slice(IDENTIFY_DOMAIN);
    message.extend_from_slice(server_id);
    message.extend_from_slice(challenge);
    verifying.verify(&message, &signature).ok()?;
    Some(ids::key_id(key))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn key_file_is_created_private_and_reloaded_identically() {
        let dir = std::env::temp_dir().join(format!("tfnet-key-{}", ids::hex(&ids::random_bytes::<6>())));
        let path = dir.join("server.key");
        let first = load_or_create(&path).unwrap();
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            assert_eq!(fs::metadata(&path).unwrap().permissions().mode() & 0o777, 0o600);
        }
        let second = load_or_create(&path).unwrap();
        assert_eq!(first.server_id, second.server_id);
        assert_eq!(first.server_id, ids::key_id(&first.public));
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            fs::set_permissions(&path, fs::Permissions::from_mode(0o640)).unwrap();
            let refused = load_or_create(&path).err().expect("a group-readable key is refused");
            assert!(refused.contains("chmod 600"), "{refused}");
        }
        fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn server_proof_signs_domain_nonce_and_url_hash() {
        let dir = std::env::temp_dir().join(format!("tfnet-key-{}", ids::hex(&ids::random_bytes::<6>())));
        let key = load_or_create(&dir.join("server.key")).unwrap();
        let nonce = [7u8; 32];
        let proof = key.server_proof(&nonce, "wss://a.example/tfnet/1");
        assert!(verify_server_proof(&key.public, &nonce, "wss://a.example/tfnet/1", &proof));
        assert!(!verify_server_proof(&key.public, &nonce, "wss://b.example/tfnet/1", &proof));
        assert!(!verify_server_proof(&key.public, &[8u8; 32], "wss://a.example/tfnet/1", &proof));
        fs::remove_dir_all(dir).unwrap();
    }
}
