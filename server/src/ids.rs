//! Random identifiers, base64url and the hashes TF.Net names.

use base64::engine::general_purpose::{STANDARD, URL_SAFE_NO_PAD};
use base64::Engine;
use rand::rngs::OsRng;
use rand::RngCore;
use sha2::{Digest, Sha256};

pub fn random_bytes<const N: usize>() -> [u8; N] {
    let mut b = [0u8; N];
    OsRng.fill_bytes(&mut b);
    b
}

pub fn b64(bytes: &[u8]) -> String {
    URL_SAFE_NO_PAD.encode(bytes)
}

pub fn b64_decode(text: &str) -> Option<Vec<u8>> {
    URL_SAFE_NO_PAD.decode(text).ok()
}

pub fn b64_std(bytes: &[u8]) -> String {
    STANDARD.encode(bytes)
}

/// A `lobby` or `match` ID: 22-character base64url of 16 random bytes.
pub fn uid() -> String {
    b64(&random_bytes::<16>())
}

pub fn is_uid(text: &str) -> bool {
    text.len() == 22 && text.bytes().all(|c| c.is_ascii_alphanumeric() || c == b'-' || c == b'_')
}

pub fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|b| format!("{b:02x}")).collect()
}

pub fn is_hex128(text: &str) -> bool {
    text.len() == 32 && text.bytes().all(|c| matches!(c, b'0'..=b'9' | b'a'..=b'f'))
}

pub fn sha256(parts: &[&[u8]]) -> [u8; 32] {
    let mut h = Sha256::new();
    for p in parts {
        h.update(p);
    }
    h.finalize().into()
}

/// `server_id` / `player_id`: the first 16 bytes of SHA-256 of a 65-byte public key, in hex.
pub fn key_id(public_key: &[u8]) -> String {
    hex(&sha256(&[public_key])[..16])
}

/// A CSPRNG seed as a decimal string (§7).
pub fn seed() -> String {
    u64::from_be_bytes(random_bytes::<8>()).to_string()
}

/// A private lobby code: 5 characters without look-alike letters or digits.
pub fn lobby_code() -> String {
    const ALPHABET: &[u8] = b"ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    random_bytes::<5>().iter().map(|b| ALPHABET[(*b as usize) % ALPHABET.len()] as char).collect()
}
