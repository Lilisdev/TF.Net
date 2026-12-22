//! RFC 8785 (JSON Canonicalization Scheme) for the values TF.Net hashes.

use serde_json::Value;
use std::fmt::Write;

/// Largest integer hashable JSON carries (§2: I-JSON, ±(2^53 − 1)); larger ones travel as decimal strings.
const MAX_EXACT_INTEGER: u64 = (1 << 53) - 1;

#[derive(Debug, PartialEq, Eq)]
pub enum CanonicalError {
    IntegerTooLarge,
    NotFinite,
    /// Not JSON, or not I-JSON: a duplicate member name, a lone surrogate, a number out of range.
    NotIJson,
}

/// Parses one message. Member names must be unique at every depth (I-JSON, RFC 7493): a message with
/// two values for one name has no single meaning, so it is refused as a whole. Lone surrogates and
/// numbers beyond the double range are refused by the JSON parser itself.
pub fn parse_message(text: &str) -> Result<Value, CanonicalError> {
    serde_json::from_str::<Strict>(text).map(|s| s.0).map_err(|_| CanonicalError::NotIJson)
}

/// Parses hashable JSON (§2): a message as above whose numbers are also all exact.
pub fn parse_hashable(text: &str) -> Result<Value, CanonicalError> {
    let value = parse_message(text)?;
    canonical(&value)?;
    Ok(value)
}

/// A `Value` whose deserialisation refuses duplicate member names.
struct Strict(Value);

impl<'de> serde::Deserialize<'de> for Strict {
    fn deserialize<D: serde::Deserializer<'de>>(d: D) -> Result<Self, D::Error> {
        d.deserialize_any(StrictVisitor).map(Strict)
    }
}

struct StrictVisitor;

impl<'de> serde::de::Visitor<'de> for StrictVisitor {
    type Value = Value;

    fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
        f.write_str("I-JSON")
    }

    fn visit_bool<E>(self, v: bool) -> Result<Value, E> {
        Ok(Value::Bool(v))
    }

    fn visit_i64<E>(self, v: i64) -> Result<Value, E> {
        Ok(Value::from(v))
    }

    fn visit_u64<E>(self, v: u64) -> Result<Value, E> {
        Ok(Value::from(v))
    }

    fn visit_f64<E: serde::de::Error>(self, v: f64) -> Result<Value, E> {
        serde_json::Number::from_f64(v).map(Value::Number).ok_or_else(|| E::custom("number out of range"))
    }

    fn visit_str<E>(self, v: &str) -> Result<Value, E> {
        Ok(Value::String(v.to_string()))
    }

    fn visit_string<E>(self, v: String) -> Result<Value, E> {
        Ok(Value::String(v))
    }

    fn visit_unit<E>(self) -> Result<Value, E> {
        Ok(Value::Null)
    }

    fn visit_seq<A: serde::de::SeqAccess<'de>>(self, mut seq: A) -> Result<Value, A::Error> {
        let mut items = Vec::new();
        while let Some(Strict(v)) = seq.next_element()? {
            items.push(v);
        }
        Ok(Value::Array(items))
    }

    fn visit_map<A: serde::de::MapAccess<'de>>(self, mut map: A) -> Result<Value, A::Error> {
        let mut out = serde_json::Map::new();
        while let Some(key) = map.next_key::<String>()? {
            if out.contains_key(&key) {
                return Err(serde::de::Error::custom("duplicate member name"));
            }
            let Strict(v) = map.next_value()?;
            out.insert(key, v);
        }
        Ok(Value::Object(out))
    }
}

pub fn canonical(value: &Value) -> Result<Vec<u8>, CanonicalError> {
    let mut out = String::new();
    encode(value, &mut out)?;
    Ok(out.into_bytes())
}

fn encode(value: &Value, out: &mut String) -> Result<(), CanonicalError> {
    match value {
        Value::Null => out.push_str("null"),
        Value::Bool(true) => out.push_str("true"),
        Value::Bool(false) => out.push_str("false"),
        Value::Number(n) => encode_number(n, out)?,
        Value::String(s) => encode_string(s, out),
        Value::Array(items) => {
            out.push('[');
            for (i, item) in items.iter().enumerate() {
                if i > 0 {
                    out.push(',');
                }
                encode(item, out)?;
            }
            out.push(']');
        }
        Value::Object(map) => {
            let mut keys: Vec<&String> = map.keys().collect();
            keys.sort_by(|a, b| a.encode_utf16().cmp(b.encode_utf16()));
            out.push('{');
            for (i, key) in keys.iter().enumerate() {
                if i > 0 {
                    out.push(',');
                }
                encode_string(key, out);
                out.push(':');
                encode(&map[key.as_str()], out)?;
            }
            out.push('}');
        }
    }
    Ok(())
}

fn encode_number(n: &serde_json::Number, out: &mut String) -> Result<(), CanonicalError> {
    if let Some(u) = n.as_u64() {
        if u > MAX_EXACT_INTEGER {
            return Err(CanonicalError::IntegerTooLarge);
        }
        let _ = write!(out, "{u}");
        return Ok(());
    }
    if let Some(i) = n.as_i64() {
        if i.unsigned_abs() > MAX_EXACT_INTEGER {
            return Err(CanonicalError::IntegerTooLarge);
        }
        let _ = write!(out, "{i}");
        return Ok(());
    }
    let f = n.as_f64().ok_or(CanonicalError::NotFinite)?;
    encode_float(f, out)
}

/// ECMAScript Number.prototype.toString for a finite double (RFC 8785 §3.2.2.3).
fn encode_float(f: f64, out: &mut String) -> Result<(), CanonicalError> {
    if !f.is_finite() {
        return Err(CanonicalError::NotFinite);
    }
    if f == 0.0 {
        out.push('0');
        return Ok(());
    }
    if f < 0.0 {
        out.push('-');
    }
    // Rust's `{:e}` prints the shortest round-trip digits: "d.ddde<exp>".
    let sci = format!("{:e}", f.abs());
    let (mantissa, exp) = sci.split_once('e').expect("LowerExp always has an exponent");
    let digits: String = mantissa.chars().filter(|c| *c != '.').collect();
    let k = digits.len() as i32;
    let n = exp.parse::<i32>().expect("LowerExp exponent is an integer") + 1;
    if k <= n && n <= 21 {
        out.push_str(&digits);
        out.extend(std::iter::repeat_n('0', (n - k) as usize));
    } else if 0 < n && n <= 21 {
        out.push_str(&digits[..n as usize]);
        out.push('.');
        out.push_str(&digits[n as usize..]);
    } else if -6 < n && n <= 0 {
        out.push_str("0.");
        out.extend(std::iter::repeat_n('0', (-n) as usize));
        out.push_str(&digits);
    } else {
        let e = n - 1;
        out.push_str(&digits[..1]);
        if k > 1 {
            out.push('.');
            out.push_str(&digits[1..]);
        }
        let _ = write!(out, "e{}{}", if e > 0 { '+' } else { '-' }, e.abs());
    }
    Ok(())
}

fn encode_string(s: &str, out: &mut String) {
    out.push('"');
    for c in s.chars() {
        match c {
            '"' => out.push_str("\\\""),
            '\\' => out.push_str("\\\\"),
            '\u{8}' => out.push_str("\\b"),
            '\u{c}' => out.push_str("\\f"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            c if (c as u32) < 0x20 => {
                let _ = write!(out, "\\u{:04x}", c as u32);
            }
            c => out.push(c),
        }
    }
    out.push('"');
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    fn text(v: Value) -> String {
        String::from_utf8(canonical(&v).unwrap()).unwrap()
    }

    #[test]
    fn sorts_keys_by_utf16_and_escapes_controls() {
        assert_eq!(text(json!({"b": 1, "a": [true, null, "x\u{1}\n"]})), "{\"a\":[true,null,\"x\\u0001\\n\"],\"b\":1}");
        assert_eq!(text(json!({"\u{e000}": 1, "\u{1f600}": 2})), "{\"\u{1f600}\":2,\"\u{e000}\":1}");
    }

    #[test]
    fn messages_with_duplicate_names_at_any_depth_are_refused() {
        assert!(parse_message(r#"{"a":1,"b":{"c":1,"c":1}}"#).is_err());
        assert!(parse_message(r#"[{"a":1},{"a":2}]"#).is_ok());
        assert_eq!(parse_message(r#"{"a":[1,2.5,null,true,"x"]}"#).unwrap(), json!({"a": [1, 2.5, null, true, "x"]}));
    }

    #[test]
    fn numbers_use_the_ecmascript_form() {
        assert_eq!(text(json!(1.5)), "1.5");
        assert_eq!(text(json!(1e21)), "1e+21");
        assert_eq!(text(json!(1e-7)), "1e-7");
        assert_eq!(text(json!(0.000001)), "0.000001");
        assert_eq!(text(json!(123456789012.0)), "123456789012");
        assert_eq!(text(json!(-0.0)), "0");
        assert_eq!(canonical(&json!(9007199254740993u64)), Err(CanonicalError::IntegerTooLarge));
        assert_eq!(canonical(&json!(9007199254740992u64)), Err(CanonicalError::IntegerTooLarge));
        assert_eq!(text(json!(9007199254740991u64)), "9007199254740991");
        assert_eq!(text(json!(-9007199254740991i64)), "-9007199254740991");
    }
}
