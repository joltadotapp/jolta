//! The S/MIME status of received mail, and its readable content.
//!
//! On macOS, Security.framework's CMS decoder checks each signature and
//! evaluates the signer's certificate against macOS trust with the S/MIME
//! policy, offline. On Windows, CryptoAPI decodes and verifies CMS signatures
//! and checks the signer's certificate chain against Windows trust for the
//! S/MIME emailProtection EKU, strictly offline, so opening a thread never
//! waits on the network for revocation or AIA data.
//! Encrypted mail is recognised but not decrypted.

use std::borrow::Cow;
#[cfg(target_os = "macos")]
use std::ptr;

#[cfg(target_os = "macos")]
use core_foundation::base::TCFType;
#[cfg(target_os = "macos")]
use core_foundation::date::CFDate;
use mail_parser::{MessageParser, MessagePart};
#[cfg(target_os = "macos")]
use security_framework::certificate::SecCertificate;
#[cfg(target_os = "macos")]
use security_framework::cms::CMSDecoder;
#[cfg(target_os = "macos")]
use security_framework::policy::SecPolicy;
#[cfg(target_os = "macos")]
use security_framework::trust::SecTrust;
#[cfg(target_os = "macos")]
use security_framework_sys::cms::{CMSDecoderCopySignerCert, CMSDecoderCopySignerStatus, CMSSignerStatus};

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Protection {
    None,
    Signed(Signature),
    Encrypted,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Signature {
    pub signer_email: Option<String>,
    pub signer_name: Option<String>,
    pub verdict: Verdict,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Verdict {
    /// Signature intact, certificate trusted, its address is the From address.
    Trusted,
    /// Signature intact, certificate not trusted; `reason` is macOS's text.
    Untrusted { reason: String },
    /// Signature intact and trusted, but the certificate is for another address.
    OtherSender,
    /// The signature does not match the content.
    Altered,
}

/// How a message is wrapped, read from its top-level Content-Type.
#[cfg_attr(not(any(target_os = "macos", target_os = "windows")), allow(dead_code))]
enum Wrapping {
    /// `multipart/signed`: the signed entity in clear, the signature beside it.
    Clear { content: Vec<u8>, signature: Vec<u8> },
    /// `application/pkcs7-mime` signed-data: the entity inside the signature.
    Opaque(Vec<u8>),
    Encrypted,
}

const SIGNED_DATA: &[u8] = &[0x2a, 0x86, 0x48, 0x86, 0xf7, 0x0d, 0x01, 0x07, 0x02];
const ENVELOPED_DATA: &[u8] = &[0x2a, 0x86, 0x48, 0x86, 0xf7, 0x0d, 0x01, 0x07, 0x03];
const AUTH_ENVELOPED_DATA: &[u8] = &[0x2a, 0x86, 0x48, 0x86, 0xf7, 0x0d, 0x01, 0x09, 0x10, 0x01, 0x17];

enum Outer {
    Clear,
    Opaque { smime_type: Option<String> },
}

/// What the top-level Content-Type says, read from the header block alone.
fn outer(raw: &[u8]) -> Option<Outer> {
    let headers = MessageParser::new().parse_headers(raw)?;
    let ct = headers.root().content_type()?;
    let subtype = ct.subtype().unwrap_or_default().to_ascii_lowercase();
    if ct.ctype().eq_ignore_ascii_case("multipart")
        && subtype == "signed"
        && ct.attribute("protocol").is_some_and(|p| {
            p.eq_ignore_ascii_case("application/pkcs7-signature") || p.eq_ignore_ascii_case("application/x-pkcs7-signature")
        })
    {
        return Some(Outer::Clear);
    }
    (ct.ctype().eq_ignore_ascii_case("application") && (subtype == "pkcs7-mime" || subtype == "x-pkcs7-mime"))
        .then(|| Outer::Opaque { smime_type: ct.attribute("smime-type").map(str::to_ascii_lowercase) })
}

/// Whether a message's header block says S/MIME, signed or encrypted.
pub fn is_smime(header: &[u8]) -> bool {
    outer(header).is_some()
}

fn wrapping(raw: &[u8]) -> Option<Wrapping> {
    let outer = outer(raw)?;
    let msg = MessageParser::new().parse(raw)?;
    let root = msg.root().root_part();
    let smime_type = match outer {
        Outer::Opaque { smime_type } => smime_type,
        Outer::Clear => {
            let mut parts = root.children();
            let (content, signature) = (parts.next()?, parts.next()?);
            return Some(Wrapping::Clear { content: crlf(content.raw()), signature: signature.decoded().into_owned() });
        }
    };
    match smime_type.as_deref() {
        Some("signed-data") => Some(Wrapping::Opaque(root.decoded().into_owned())),
        Some("enveloped-data" | "authenveloped-data") => Some(Wrapping::Encrypted),
        Some(_) => None,
        None => opaque_kind(&root),
    }
}

/// An `application/pkcs7-mime` part without `smime-type`, told apart by the
/// content type OID at the start of its CMS ContentInfo.
fn opaque_kind(part: &MessagePart) -> Option<Wrapping> {
    let der = part.decoded();
    match content_type_oid(&der)? {
        SIGNED_DATA => Some(Wrapping::Opaque(der.into_owned())),
        ENVELOPED_DATA | AUTH_ENVELOPED_DATA => Some(Wrapping::Encrypted),
        _ => None,
    }
}

/// The OID bytes of `ContentInfo ::= SEQUENCE { contentType OID, ... }`.
fn content_type_oid(der: &[u8]) -> Option<&[u8]> {
    if der.first() != Some(&0x30) {
        return None;
    }
    let len = *der.get(1)?;
    let at = match len {
        0x80 => 2,
        l if l < 0x80 => 2,
        l => 2 + (l & 0x7f) as usize,
    };
    if der.get(at) != Some(&0x06) {
        return None;
    }
    let n = *der.get(at + 1)? as usize;
    der.get(at + 2..at + 2 + n)
}

/// The bytes a clear signature covers use CRLF line ends (RFC 8551 3.1.1),
/// whatever the stored copy has.
fn crlf(bytes: &[u8]) -> Vec<u8> {
    let mut out = Vec::with_capacity(bytes.len() + bytes.len() / 32);
    for (i, &b) in bytes.iter().enumerate() {
        if b == b'\n' && (i == 0 || bytes[i - 1] != b'\r') {
            out.push(b'\r');
        }
        out.push(b);
    }
    out
}

/// The message as a reader should see it. For S/MIME-signed mail: the outer
/// headers (From, Subject and so on) on top of the signed entity, so its
/// text and attachments are the message's and the signature is not an
/// attachment. Anything else comes back as it is.
pub fn readable(raw: &[u8]) -> Cow<'_, [u8]> {
    let inner = match wrapping(raw) {
        Some(Wrapping::Clear { content, .. }) => content,
        #[cfg(target_os = "macos")]
        Some(Wrapping::Opaque(der)) => match decode(&der, None).and_then(|d| d.get_content().ok()) {
            Some(content) if !content.is_empty() => content,
            _ => return Cow::Borrowed(raw),
        },
        #[cfg(target_os = "windows")]
        Some(Wrapping::Opaque(der)) => match win::opaque_content(&der) {
            Some(content) if !content.is_empty() => content,
            _ => return Cow::Borrowed(raw),
        },
        #[cfg(not(any(target_os = "macos", target_os = "windows")))]
        Some(Wrapping::Opaque(_)) => return Cow::Borrowed(raw),
        Some(Wrapping::Encrypted) | None => return Cow::Borrowed(raw),
    };
    let mut out = outer_headers(raw);
    out.extend_from_slice(&inner);
    Cow::Owned(out)
}

/// The header block minus the fields that describe the outer body, such as
/// an opaque message's `Content-Disposition: attachment; filename=smime.p7m`.
fn outer_headers(raw: &[u8]) -> Vec<u8> {
    let mut out = Vec::new();
    let mut keep = true;
    for line in raw.split_inclusive(|&b| b == b'\n') {
        if line == b"\r\n" || line == b"\n" {
            break;
        }
        if !line.starts_with(b" ") && !line.starts_with(b"\t") {
            let name = line.split(|&b| b == b':').next().unwrap_or_default();
            let name = String::from_utf8_lossy(name).trim().to_ascii_lowercase();
            keep = !name.starts_with("content-") && name != "mime-version";
        }
        if keep {
            out.extend_from_slice(line);
        }
    }
    out
}

/// Whether `raw` is signed or encrypted, and what its signature is worth for
/// a message from `from_addr`.
#[cfg(target_os = "macos")]
pub fn inspect(raw: &[u8], from_addr: &str) -> Protection {
    let decoder = match wrapping(raw) {
        None => return Protection::None,
        Some(Wrapping::Encrypted) => return Protection::Encrypted,
        // A signature that carries its own content would be checked against
        // that content, not the text beside it that the reader shows.
        Some(Wrapping::Clear { signature, .. }) if decode(&signature, None).is_some_and(|d| d.get_content().is_ok_and(|c| !c.is_empty())) => None,
        Some(Wrapping::Clear { content, signature }) => decode(&signature, Some(&content)),
        Some(Wrapping::Opaque(der)) => decode(&der, None),
    };
    let Some(decoder) = decoder else {
        return Protection::Signed(Signature { signer_email: None, signer_name: None, verdict: Verdict::Altered });
    };
    match signature(&decoder, from_addr) {
        Some(s) => Protection::Signed(s),
        None => Protection::None,
    }
}

/// Whether `raw` is signed or encrypted, and what its signature is worth for
/// a message from `from_addr`.
#[cfg(target_os = "windows")]
pub fn inspect(raw: &[u8], from_addr: &str) -> Protection {
    win::inspect(raw, from_addr)
}

/// Whether `raw` is signed or encrypted. Platform CMS verification is available
/// on macOS and Windows; on other platforms signed mail is recognised and reported as unverified.
#[cfg(not(any(target_os = "macos", target_os = "windows")))]
pub fn inspect(raw: &[u8], _from_addr: &str) -> Protection {
    match wrapping(raw) {
        None => Protection::None,
        Some(Wrapping::Encrypted) => Protection::Encrypted,
        Some(Wrapping::Clear { .. } | Wrapping::Opaque(_)) => Protection::Signed(Signature {
            signer_email: None,
            signer_name: None,
            verdict: Verdict::Untrusted { reason: "S/MIME verification is not available on this platform yet".into() },
        }),
    }
}

#[cfg(target_os = "macos")]
fn decode(der: &[u8], detached: Option<&[u8]>) -> Option<CMSDecoder> {
    let decoder = CMSDecoder::create().ok()?;
    decoder.update_message(der).ok()?;
    if let Some(content) = detached {
        decoder.set_detached_content(content).ok()?;
    }
    decoder.finalize_message().ok()?;
    Some(decoder)
}

/// The first signer's signature. `None` when the message has no signer.
#[cfg(target_os = "macos")]
fn signature(decoder: &CMSDecoder, from_addr: &str) -> Option<Signature> {
    if decoder.get_num_signers().ok()? == 0 {
        return None;
    }
    let (status, trust) = signer_status(decoder);
    let cert = signer_cert(decoder);
    let addresses: Vec<String> = cert.as_ref().and_then(|c| c.email_addresses().ok()).unwrap_or_default();
    let signer_email = addresses
        .iter()
        .find(|a| a.eq_ignore_ascii_case(from_addr))
        .or(addresses.first())
        .cloned();
    let signer_name = cert
        .map(|c| c.subject_summary())
        .filter(|n| !n.is_empty() && !signer_email.as_ref().is_some_and(|e| e.eq_ignore_ascii_case(n)));
    let verdict = match (status, trust) {
        (CMSSignerStatus::kCMSSignerValid, Some(mut trust)) => verdict(evaluate(decoder, &mut trust), &addresses, from_addr),
        (CMSSignerStatus::kCMSSignerValid, None) => verdict(Err("no certificate".into()), &addresses, from_addr),
        _ => Verdict::Altered,
    };
    Some(Signature { signer_email, signer_name, verdict })
}

/// The verdict on an intact signature. Untrusted wins over another sender:
/// an address in a certificate nobody vouches for says nothing.
#[cfg_attr(not(any(target_os = "macos", target_os = "windows")), allow(dead_code))]
fn verdict(trust: Result<(), String>, cert_addresses: &[String], from_addr: &str) -> Verdict {
    if let Err(reason) = trust {
        return Verdict::Untrusted { reason };
    }
    if cert_addresses.iter().any(|a| a.eq_ignore_ascii_case(from_addr.trim())) {
        Verdict::Trusted
    } else {
        Verdict::OtherSender
    }
}

/// Trust as of the signing time when the signature states a past one, so a
/// certificate that expired after the mail was signed still counts. No
/// network: revocation comes from what macOS has cached.
#[cfg(target_os = "macos")]
fn evaluate(decoder: &CMSDecoder, trust: &mut SecTrust) -> Result<(), String> {
    if let Ok(signed) = decoder.get_signer_signing_time(0)
        && signed <= CFDate::now().abs_time()
    {
        trust.set_trust_verify_date(&CFDate::new(signed)).map_err(|e| e.to_string())?;
    }
    trust.set_network_fetch_allowed(false).map_err(|e| e.to_string())?;
    trust.evaluate_with_error().map_err(|e| e.description().to_string().trim_end_matches('.').to_string())
}

#[cfg(target_os = "macos")]
#[link(name = "Security", kind = "framework")]
unsafe extern "C" {
    static kSecPolicyAppleSMIME: core_foundation::string::CFStringRef;
    fn SecPolicyCreateWithProperties(
        identifier: core_foundation::base::CFTypeRef,
        properties: core_foundation::dictionary::CFDictionaryRef,
    ) -> security_framework_sys::base::SecPolicyRef;
}

#[cfg(target_os = "macos")]
fn smime_policy() -> SecPolicy {
    unsafe { SecPolicy::wrap_under_create_rule(SecPolicyCreateWithProperties(kSecPolicyAppleSMIME.cast(), ptr::null())) }
}

/// Signer 0's status without a trust evaluation (the crate's wrapper always
/// evaluates, with network access); `evaluate` does that offline instead.
#[cfg(target_os = "macos")]
fn signer_status(decoder: &CMSDecoder) -> (CMSSignerStatus, Option<SecTrust>) {
    let policy = smime_policy();
    let mut status = CMSSignerStatus::kCMSSignerUnsigned;
    let mut trust = ptr::null_mut();
    let mut cert_result = 0;
    let rc = unsafe {
        CMSDecoderCopySignerStatus(
            decoder.as_concrete_TypeRef(),
            0,
            policy.as_CFTypeRef(),
            0,
            &mut status,
            &mut trust,
            &mut cert_result,
        )
    };
    let trust = (!trust.is_null()).then(|| unsafe { SecTrust::wrap_under_create_rule(trust) });
    if rc != 0 { (CMSSignerStatus::kCMSSignerUnsigned, trust) } else { (status, trust) }
}

#[cfg(target_os = "macos")]
fn signer_cert(decoder: &CMSDecoder) -> Option<SecCertificate> {
    let mut cert = ptr::null_mut();
    let rc = unsafe { CMSDecoderCopySignerCert(decoder.as_concrete_TypeRef(), 0, &mut cert) };
    (rc == 0 && !cert.is_null()).then(|| unsafe { SecCertificate::wrap_under_create_rule(cert) })
}

#[cfg(target_os = "windows")]
mod win {
    use std::ffi::{CStr, c_void};
    use std::mem::{size_of, zeroed};
    use std::ptr;
    use std::time::{SystemTime, UNIX_EPOCH};

    use windows_sys::Win32::Foundation::{
        CERT_E_CHAINING, CERT_E_EXPIRED, CERT_E_INVALID_NAME, CERT_E_UNTRUSTEDROOT, CERT_E_WRONG_USAGE, CRYPT_E_REVOKED, FILETIME,
        TRUST_E_BASIC_CONSTRAINTS, TRUST_E_CERT_SIGNATURE, TRUST_E_EXPLICIT_DISTRUST,
    };
    use windows_sys::Win32::Security::Cryptography::{
        CERT_ALT_NAME_INFO, CERT_CHAIN_CACHE_ONLY_URL_RETRIEVAL, CERT_CHAIN_CONTEXT, CERT_CHAIN_DISABLE_AIA,
        CERT_CHAIN_DISABLE_AUTH_ROOT_AUTO_UPDATE, CERT_CHAIN_PARA, CERT_CHAIN_POLICY_BASE,
        CERT_CHAIN_POLICY_IGNORE_ALL_REV_UNKNOWN_FLAGS, CERT_CHAIN_POLICY_PARA, CERT_CHAIN_POLICY_STATUS,
        CERT_CHAIN_REVOCATION_CHECK_CACHE_ONLY, CERT_CHAIN_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT, CERT_CONTEXT, CERT_FIND_CERT_ID,
        CERT_FIND_SUBJECT_CERT, CERT_NAME_INFO, CERT_NAME_SIMPLE_DISPLAY_TYPE, CERT_STORE_PROV_MSG,
        CERT_TRUST_HAS_EXCLUDED_NAME_CONSTRAINT, CERT_TRUST_HAS_NOT_PERMITTED_NAME_CONSTRAINT,
        CERT_TRUST_INVALID_BASIC_CONSTRAINTS, CERT_TRUST_INVALID_NAME_CONSTRAINTS, CERT_TRUST_IS_EXPLICIT_DISTRUST,
        CERT_TRUST_IS_NOT_SIGNATURE_VALID, CERT_TRUST_IS_NOT_TIME_VALID, CERT_TRUST_IS_NOT_VALID_FOR_USAGE,
        CERT_TRUST_IS_PARTIAL_CHAIN, CERT_TRUST_IS_REVOKED, CERT_TRUST_IS_UNTRUSTED_ROOT, CERT_USAGE_MATCH,
        CMSG_CONTENT_PARAM, CMSG_CTRL_VERIFY_SIGNATURE_EX, CMSG_CTRL_VERIFY_SIGNATURE_EX_PARA, CMSG_DETACHED_FLAG,
        CMSG_SIGNED, CMSG_SIGNER_CERT_ID_PARAM, CMSG_SIGNER_CERT_INFO_PARAM, CMSG_SIGNER_COUNT_PARAM, CMSG_SIGNER_INFO,
        CMSG_SIGNER_INFO_PARAM, CMSG_TYPE_PARAM, CMSG_VERIFY_SIGNER_CERT, CTL_USAGE, CertCloseStore,
        CertFindCertificateInStore, CertFindExtension, CertFreeCertificateChain, CertFreeCertificateContext,
        CertGetCertificateChain, CertGetNameStringW, CertOpenStore, CertVerifyCertificateChainPolicy, CryptDecodeObjectEx,
        CryptMsgClose, CryptMsgControl, CryptMsgGetParam, CryptMsgOpenToDecode, CryptMsgUpdate, HCERTCHAINENGINE, HCERTSTORE,
        PKCS_7_ASN_ENCODING, USAGE_MATCH_TYPE_AND, X509_ALTERNATE_NAME, X509_ASN_ENCODING, X509_CHOICE_OF_TIME,
        X509_UNICODE_NAME, szOID_PKIX_KP_EMAIL_PROTECTION, szOID_RSA_emailAddr, szOID_RSA_signingTime, szOID_SUBJECT_ALT_NAME,
        szOID_SUBJECT_ALT_NAME2,
    };
    use windows_sys::core::PCSTR;

    use super::{Protection, Signature, Verdict, Wrapping, verdict, wrapping};

    const ENCODING: u32 = PKCS_7_ASN_ENCODING | X509_ASN_ENCODING;
    const CERT_ALT_NAME_RFC822_NAME: u32 = 2;
    const FILETIME_UNIX_EPOCH_TICKS: u64 = 116_444_736_000_000_000;

    const OFFLINE_CHAIN_FLAGS: u32 = CERT_CHAIN_CACHE_ONLY_URL_RETRIEVAL
        | CERT_CHAIN_DISABLE_AIA
        | CERT_CHAIN_DISABLE_AUTH_ROOT_AUTO_UPDATE
        | CERT_CHAIN_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT
        | CERT_CHAIN_REVOCATION_CHECK_CACHE_ONLY;

    struct CryptMsg(*mut c_void);

    impl Drop for CryptMsg {
        fn drop(&mut self) {
            unsafe {
                CryptMsgClose(self.0);
            }
        }
    }

    struct CertStore(HCERTSTORE);

    impl CertStore {
        fn from_msg(msg: &CryptMsg) -> Option<Self> {
            let store = unsafe { CertOpenStore(CERT_STORE_PROV_MSG, ENCODING, 0, 0, msg.0) };
            (!store.is_null()).then_some(Self(store))
        }
    }

    impl Drop for CertStore {
        fn drop(&mut self) {
            unsafe {
                CertCloseStore(self.0, 0);
            }
        }
    }

    struct CertContext(*const CERT_CONTEXT);

    impl Drop for CertContext {
        fn drop(&mut self) {
            unsafe {
                CertFreeCertificateContext(self.0);
            }
        }
    }

    struct CertChain(*const CERT_CHAIN_CONTEXT);

    impl Drop for CertChain {
        fn drop(&mut self) {
            unsafe {
                CertFreeCertificateChain(self.0);
            }
        }
    }

    pub(super) fn opaque_content(der: &[u8]) -> Option<Vec<u8>> {
        let msg = decode_msg(der, None)?;
        msg_param_bytes(&msg, CMSG_CONTENT_PARAM, 0)
    }

    pub(super) fn inspect(raw: &[u8], from_addr: &str) -> Protection {
        inspect_with_engine(raw, from_addr, ptr::null_mut())
    }

    pub(super) fn inspect_with_engine(raw: &[u8], from_addr: &str, chain_engine: HCERTCHAINENGINE) -> Protection {
        let msg = match wrapping(raw) {
            None => return Protection::None,
            Some(Wrapping::Encrypted) => return Protection::Encrypted,
            // A signature that carries its own content would be checked against
            // that content, not the text beside it that the reader shows.
            Some(Wrapping::Clear { signature, .. }) if has_embedded_content(&signature) => None,
            Some(Wrapping::Clear { content, signature }) => decode_msg(&signature, Some(&content)),
            Some(Wrapping::Opaque(der)) => decode_msg(&der, None),
        };
        let Some(msg) = msg else {
            return Protection::Signed(Signature { signer_email: None, signer_name: None, verdict: Verdict::Altered });
        };
        match signature(&msg, from_addr, chain_engine) {
            Some(s) => Protection::Signed(s),
            None => Protection::None,
        }
    }

    fn has_embedded_content(signature: &[u8]) -> bool {
        decode_msg(signature, None)
            .and_then(|msg| msg_param_bytes(&msg, CMSG_CONTENT_PARAM, 0))
            .is_some_and(|c| !c.is_empty())
    }

    fn decode_msg(der: &[u8], detached: Option<&[u8]>) -> Option<CryptMsg> {
        let der_len = u32::try_from(der.len()).ok()?;
        let flags = if detached.is_some() { CMSG_DETACHED_FLAG } else { 0 };
        let handle = unsafe { CryptMsgOpenToDecode(ENCODING, flags, 0, 0, ptr::null(), ptr::null()) };
        if handle.is_null() {
            return None;
        }
        let msg = CryptMsg(handle);
        let der_ptr = if der.is_empty() { ptr::null() } else { der.as_ptr() };
        if unsafe { CryptMsgUpdate(msg.0, der_ptr, der_len, 1) } == 0 {
            return None;
        }
        if msg_type(&msg) != Some(CMSG_SIGNED) {
            return None;
        }
        if let Some(content) = detached {
            let content_len = u32::try_from(content.len()).ok()?;
            let content_ptr = if content.is_empty() { ptr::null() } else { content.as_ptr() };
            if unsafe { CryptMsgUpdate(msg.0, content_ptr, content_len, 1) } == 0 {
                return None;
            }
        }
        Some(msg)
    }

    fn msg_type(msg: &CryptMsg) -> Option<u32> {
        let mut kind: u32 = 0;
        let mut size = size_of::<u32>() as u32;
        let ok = unsafe { CryptMsgGetParam(msg.0, CMSG_TYPE_PARAM, 0, (&raw mut kind).cast(), &raw mut size) };
        (ok != 0 && size == size_of::<u32>() as u32).then_some(kind)
    }

    fn signer_count(msg: &CryptMsg) -> Option<u32> {
        let mut count: u32 = 0;
        let mut size = size_of::<u32>() as u32;
        let ok = unsafe { CryptMsgGetParam(msg.0, CMSG_SIGNER_COUNT_PARAM, 0, (&raw mut count).cast(), &raw mut size) };
        (ok != 0 && size == size_of::<u32>() as u32).then_some(count)
    }

    fn msg_param_bytes(msg: &CryptMsg, param: u32, index: u32) -> Option<Vec<u8>> {
        let mut size: u32 = 0;
        if unsafe { CryptMsgGetParam(msg.0, param, index, ptr::null_mut(), &raw mut size) } == 0 {
            return None;
        }
        let mut buf = vec![0u8; size as usize];
        if size > 0 && unsafe { CryptMsgGetParam(msg.0, param, index, buf.as_mut_ptr().cast(), &raw mut size) } == 0 {
            return None;
        }
        buf.truncate(size as usize);
        Some(buf)
    }

    /// Reads a CryptoAPI structured parameter into an 8-byte aligned buffer.
    fn msg_param_aligned(msg: &CryptMsg, param: u32, index: u32) -> Option<Vec<u64>> {
        let mut size: u32 = 0;
        if unsafe { CryptMsgGetParam(msg.0, param, index, ptr::null_mut(), &raw mut size) } == 0 || size == 0 {
            return None;
        }
        let mut buf = vec![0u64; (size as usize).div_ceil(size_of::<u64>())];
        if unsafe { CryptMsgGetParam(msg.0, param, index, buf.as_mut_ptr().cast(), &raw mut size) } == 0 {
            return None;
        }
        Some(buf)
    }

    fn decode_object_aligned(struct_type: PCSTR, encoded: &[u8]) -> Option<Vec<u64>> {
        let len = u32::try_from(encoded.len()).ok()?;
        let mut size: u32 = 0;
        if unsafe {
            CryptDecodeObjectEx(ENCODING, struct_type, encoded.as_ptr(), len, 0, ptr::null(), ptr::null_mut(), &raw mut size)
        } == 0
            || size == 0
        {
            return None;
        }
        let mut buf = vec![0u64; (size as usize).div_ceil(size_of::<u64>())];
        if unsafe {
            CryptDecodeObjectEx(
                ENCODING,
                struct_type,
                encoded.as_ptr(),
                len,
                0,
                ptr::null(),
                buf.as_mut_ptr().cast(),
                &raw mut size,
            )
        } == 0
        {
            return None;
        }
        Some(buf)
    }

    /// The first signer's signature. `None` when the message has no signer.
    fn signature(msg: &CryptMsg, from_addr: &str, chain_engine: HCERTCHAINENGINE) -> Option<Signature> {
        if signer_count(msg)? == 0 {
            return None;
        }
        let Some(store) = CertStore::from_msg(msg) else {
            return Some(Signature { signer_email: None, signer_name: None, verdict: Verdict::Altered });
        };
        let Some(cert) = signer_cert(msg, &store) else {
            return Some(Signature { signer_email: None, signer_name: None, verdict: Verdict::Altered });
        };

        let addresses = cert_email_addresses(&cert);
        let signer_email = addresses
            .iter()
            .find(|a| a.eq_ignore_ascii_case(from_addr.trim()))
            .or(addresses.first())
            .cloned();
        let signer_name = cert_display_name(cert.0)
            .filter(|n| !n.is_empty() && !signer_email.as_ref().is_some_and(|e| e.eq_ignore_ascii_case(n)));

        if !verify_signature(msg, &cert) {
            return Some(Signature { signer_email, signer_name, verdict: Verdict::Altered });
        }

        let signing_time = signing_time(msg);
        let trust = evaluate_chain(&cert, &store, signing_time, chain_engine);
        let verdict = verdict(trust, &addresses, from_addr);
        Some(Signature { signer_email, signer_name, verdict })
    }

    fn signer_cert(msg: &CryptMsg, store: &CertStore) -> Option<CertContext> {
        if let Some(cert_id) = msg_param_aligned(msg, CMSG_SIGNER_CERT_ID_PARAM, 0) {
            let ctx = unsafe {
                CertFindCertificateInStore(store.0, ENCODING, 0, CERT_FIND_CERT_ID, cert_id.as_ptr().cast(), ptr::null())
            };
            if !ctx.is_null() {
                return Some(CertContext(ctx));
            }
        }
        let cert_info = msg_param_aligned(msg, CMSG_SIGNER_CERT_INFO_PARAM, 0)?;
        let ctx = unsafe {
            CertFindCertificateInStore(store.0, ENCODING, 0, CERT_FIND_SUBJECT_CERT, cert_info.as_ptr().cast(), ptr::null())
        };
        (!ctx.is_null()).then_some(CertContext(ctx))
    }

    fn verify_signature(msg: &CryptMsg, cert: &CertContext) -> bool {
        let para = CMSG_CTRL_VERIFY_SIGNATURE_EX_PARA {
            cbSize: size_of::<CMSG_CTRL_VERIFY_SIGNATURE_EX_PARA>() as u32,
            hCryptProv: 0,
            dwSignerIndex: 0,
            dwSignerType: CMSG_VERIFY_SIGNER_CERT,
            pvSigner: cert.0 as *mut c_void,
        };
        unsafe { CryptMsgControl(msg.0, 0, CMSG_CTRL_VERIFY_SIGNATURE_EX, (&raw const para).cast()) != 0 }
    }

    /// Past signing time from CMS authenticated attributes, if present.
    fn signing_time(msg: &CryptMsg) -> Option<FILETIME> {
        let buf = msg_param_aligned(msg, CMSG_SIGNER_INFO_PARAM, 0)?;
        let info = unsafe { &*(buf.as_ptr().cast::<CMSG_SIGNER_INFO>()) };
        let attrs = if info.AuthAttrs.cAttr == 0 || info.AuthAttrs.rgAttr.is_null() {
            &[]
        } else {
            unsafe { std::slice::from_raw_parts(info.AuthAttrs.rgAttr, info.AuthAttrs.cAttr as usize) }
        };
        let target_oid = unsafe { CStr::from_ptr(szOID_RSA_signingTime.cast()) };
        for attr in attrs {
            if attr.pszObjId.is_null() || attr.cValue == 0 || attr.rgValue.is_null() {
                continue;
            }
            let oid = unsafe { CStr::from_ptr(attr.pszObjId.cast()) };
            if oid != target_oid {
                continue;
            }
            let blob = unsafe { &*attr.rgValue };
            if blob.pbData.is_null() || blob.cbData == 0 {
                continue;
            }
            let mut ft: FILETIME = unsafe { zeroed() };
            let mut size = size_of::<FILETIME>() as u32;
            let ok = unsafe {
                CryptDecodeObjectEx(
                    ENCODING,
                    X509_CHOICE_OF_TIME,
                    blob.pbData,
                    blob.cbData,
                    0,
                    ptr::null(),
                    (&raw mut ft).cast(),
                    &raw mut size,
                )
            };
            if ok != 0 && filetime_to_u64(ft) <= now_filetime_u64() {
                return Some(ft);
            }
        }
        None
    }

    fn filetime_to_u64(ft: FILETIME) -> u64 {
        u64::from(ft.dwLowDateTime) | (u64::from(ft.dwHighDateTime) << 32)
    }

    fn now_filetime_u64() -> u64 {
        let elapsed = SystemTime::now().duration_since(UNIX_EPOCH).unwrap_or_default();
        let ticks = elapsed.as_secs().saturating_mul(10_000_000).saturating_add(u64::from(elapsed.subsec_nanos() / 100));
        FILETIME_UNIX_EPOCH_TICKS.saturating_add(ticks)
    }

    /// Evaluates the signer certificate chain offline for S/MIME emailProtection.
    fn evaluate_chain(
        cert: &CertContext,
        msg_store: &CertStore,
        signing_time: Option<FILETIME>,
        chain_engine: HCERTCHAINENGINE,
    ) -> Result<(), String> {
        let mut eku_oid = szOID_PKIX_KP_EMAIL_PROTECTION as *mut u8;
        let chain_para = CERT_CHAIN_PARA {
            cbSize: size_of::<CERT_CHAIN_PARA>() as u32,
            RequestedUsage: CERT_USAGE_MATCH {
                dwType: USAGE_MATCH_TYPE_AND,
                Usage: CTL_USAGE { cUsageIdentifier: 1, rgpszUsageIdentifier: &raw mut eku_oid },
            },
            ..unsafe { zeroed() }
        };
        let time_ptr = signing_time.as_ref().map_or(ptr::null(), |ft| ft as *const FILETIME);
        let mut chain_ptr = ptr::null_mut();
        let ok = unsafe {
            CertGetCertificateChain(
                chain_engine,
                cert.0,
                time_ptr,
                msg_store.0,
                &raw const chain_para,
                OFFLINE_CHAIN_FLAGS,
                ptr::null(),
                &raw mut chain_ptr,
            )
        };
        if ok == 0 || chain_ptr.is_null() {
            return Err("could not build certificate chain".into());
        }
        let chain = CertChain(chain_ptr);

        let policy_para = CERT_CHAIN_POLICY_PARA {
            cbSize: size_of::<CERT_CHAIN_POLICY_PARA>() as u32,
            dwFlags: CERT_CHAIN_POLICY_IGNORE_ALL_REV_UNKNOWN_FLAGS,
            pvExtraPolicyPara: ptr::null_mut(),
        };
        let mut policy_status = CERT_CHAIN_POLICY_STATUS { cbSize: size_of::<CERT_CHAIN_POLICY_STATUS>() as u32, ..unsafe { zeroed() } };
        let verified = unsafe {
            CertVerifyCertificateChainPolicy(CERT_CHAIN_POLICY_BASE, chain.0, &raw const policy_para, &raw mut policy_status)
        };
        if verified == 0 {
            return Err("could not evaluate certificate policy".into());
        }
        if policy_status.dwError != 0 {
            return Err(format_chain_error(&chain, &policy_status));
        }

        // Belt-and-suspenders check on the chain's own trust status bits,
        // ignoring only offline/unknown revocation (since we never hit the network).
        let status = unsafe { (*chain.0).TrustStatus.dwErrorStatus };
        let hard_errors = status
            & (CERT_TRUST_IS_REVOKED
                | CERT_TRUST_IS_EXPLICIT_DISTRUST
                | CERT_TRUST_IS_NOT_TIME_VALID
                | CERT_TRUST_IS_NOT_VALID_FOR_USAGE
                | CERT_TRUST_IS_NOT_SIGNATURE_VALID
                | CERT_TRUST_IS_UNTRUSTED_ROOT
                | CERT_TRUST_IS_PARTIAL_CHAIN
                | CERT_TRUST_INVALID_BASIC_CONSTRAINTS
                | CERT_TRUST_INVALID_NAME_CONSTRAINTS
                | CERT_TRUST_HAS_EXCLUDED_NAME_CONSTRAINT
                | CERT_TRUST_HAS_NOT_PERMITTED_NAME_CONSTRAINT);
        if hard_errors != 0 {
            return Err(format_status_error(&chain, hard_errors, 0, -1, -1));
        }

        Ok(())
    }

    fn format_chain_error(chain: &CertChain, policy_status: &CERT_CHAIN_POLICY_STATUS) -> String {
        let status = unsafe { (*chain.0).TrustStatus.dwErrorStatus };
        format_status_error(chain, status, policy_status.dwError, policy_status.lChainIndex, policy_status.lElementIndex)
    }

    fn format_status_error(chain: &CertChain, status: u32, policy_error: u32, chain_idx: i32, elem_idx: i32) -> String {
        let failing_cert = chain_element_cert(chain, chain_idx, elem_idx).or_else(|| chain_element_cert(chain, 0, 0));
        let cert_name = failing_cert.and_then(cert_display_name);
        let phrase = error_phrase(status, policy_error as i32);
        match cert_name {
            Some(name) if !name.is_empty() => format!("“{name}” certificate {phrase}"),
            _ => phrase.to_string(),
        }
    }

    fn chain_element_cert(chain: &CertChain, chain_idx: i32, elem_idx: i32) -> Option<*const CERT_CONTEXT> {
        let chain_ref = unsafe { &*chain.0 };
        if chain_idx < 0 || elem_idx < 0 || chain_ref.rgpChain.is_null() {
            return None;
        }
        let ci = chain_idx as usize;
        if ci >= chain_ref.cChain as usize {
            return None;
        }
        let simple_ptr = unsafe { *chain_ref.rgpChain.add(ci) };
        if simple_ptr.is_null() {
            return None;
        }
        let simple = unsafe { &*simple_ptr };
        let ei = elem_idx as usize;
        if ei >= simple.cElement as usize || simple.rgpElement.is_null() {
            return None;
        }
        let elem_ptr = unsafe { *simple.rgpElement.add(ei) };
        if elem_ptr.is_null() {
            return None;
        }
        let ctx = unsafe { (*elem_ptr).pCertContext };
        (!ctx.is_null()).then_some(ctx)
    }

    fn error_phrase(status: u32, policy_error: i32) -> &'static str {
        if status & CERT_TRUST_IS_REVOKED != 0 || policy_error == CRYPT_E_REVOKED {
            "is revoked"
        } else if status & CERT_TRUST_IS_EXPLICIT_DISTRUST != 0 || policy_error == TRUST_E_EXPLICIT_DISTRUST {
            "is blocked"
        } else if status & CERT_TRUST_IS_NOT_TIME_VALID != 0 || policy_error == CERT_E_EXPIRED {
            "is expired"
        } else if status & CERT_TRUST_IS_NOT_VALID_FOR_USAGE != 0 || policy_error == CERT_E_WRONG_USAGE {
            "is not valid for S/MIME"
        } else if status & CERT_TRUST_IS_NOT_SIGNATURE_VALID != 0 || policy_error == TRUST_E_CERT_SIGNATURE {
            "has an invalid signature"
        } else if status & CERT_TRUST_INVALID_BASIC_CONSTRAINTS != 0 || policy_error == TRUST_E_BASIC_CONSTRAINTS {
            "has invalid basic constraints"
        } else if status
            & (CERT_TRUST_INVALID_NAME_CONSTRAINTS
                | CERT_TRUST_HAS_EXCLUDED_NAME_CONSTRAINT
                | CERT_TRUST_HAS_NOT_PERMITTED_NAME_CONSTRAINT)
            != 0
            || policy_error == CERT_E_INVALID_NAME
        {
            "violates name constraints"
        } else if status & (CERT_TRUST_IS_UNTRUSTED_ROOT | CERT_TRUST_IS_PARTIAL_CHAIN) != 0
            || policy_error == CERT_E_UNTRUSTEDROOT
            || policy_error == CERT_E_CHAINING
        {
            "is not trusted"
        } else {
            "is not trusted"
        }
    }

    fn cert_display_name(cert: *const CERT_CONTEXT) -> Option<String> {
        let len = unsafe { CertGetNameStringW(cert, CERT_NAME_SIMPLE_DISPLAY_TYPE, 0, ptr::null(), ptr::null_mut(), 0) };
        if len <= 1 {
            return None;
        }
        let mut buf = vec![0u16; len as usize];
        let written = unsafe { CertGetNameStringW(cert, CERT_NAME_SIMPLE_DISPLAY_TYPE, 0, ptr::null(), buf.as_mut_ptr(), len) };
        if written <= 1 {
            return None;
        }
        let s = String::from_utf16_lossy(&buf[..(written as usize - 1)]).trim().to_string();
        (!s.is_empty()).then_some(s)
    }

    /// Collects all email addresses from Subject Alternative Name (`rfc822Name`)
    /// and Subject DN (`emailAddress` / `szOID_RSA_emailAddr`), deduplicated.
    fn cert_email_addresses(cert: &CertContext) -> Vec<String> {
        let mut out = Vec::new();
        let cert_info = unsafe { (*cert.0).pCertInfo };
        if cert_info.is_null() {
            return out;
        }
        let info = unsafe { &*cert_info };

        // 1. SAN rfc822Name entries (preferred by RFC 8551 / RFC 5280).
        if info.cExtension > 0 && !info.rgExtension.is_null() {
            for oid in [szOID_SUBJECT_ALT_NAME2, szOID_SUBJECT_ALT_NAME] {
                let ext = unsafe { CertFindExtension(oid, info.cExtension, info.rgExtension) };
                if ext.is_null() {
                    continue;
                }
                let blob = unsafe { &(*ext).Value };
                if blob.pbData.is_null() || blob.cbData == 0 {
                    continue;
                }
                let raw = unsafe { std::slice::from_raw_parts(blob.pbData, blob.cbData as usize) };
                let Some(decoded) = decode_object_aligned(X509_ALTERNATE_NAME, raw) else {
                    continue;
                };
                let alt = unsafe { &*(decoded.as_ptr().cast::<CERT_ALT_NAME_INFO>()) };
                if alt.cAltEntry == 0 || alt.rgAltEntry.is_null() {
                    continue;
                }
                let entries = unsafe { std::slice::from_raw_parts(alt.rgAltEntry, alt.cAltEntry as usize) };
                for entry in entries {
                    if entry.dwAltNameChoice != CERT_ALT_NAME_RFC822_NAME {
                        continue;
                    }
                    let ptr = unsafe { entry.Anonymous.pwszRfc822Name };
                    if let Some(addr) = read_pwstr(ptr) {
                        push_unique_email(&mut out, addr);
                    }
                }
            }
        }

        // 2. Subject DN emailAddress (OID 1.2.840.113549.1.9.1).
        if !info.Subject.pbData.is_null() && info.Subject.cbData > 0 {
            let raw = unsafe { std::slice::from_raw_parts(info.Subject.pbData, info.Subject.cbData as usize) };
            if let Some(decoded) = decode_object_aligned(X509_UNICODE_NAME, raw) {
                let name_info = unsafe { &*(decoded.as_ptr().cast::<CERT_NAME_INFO>()) };
                let email_oid = unsafe { CStr::from_ptr(szOID_RSA_emailAddr.cast()) };
                let rdns = if name_info.cRDN == 0 || name_info.rgRDN.is_null() {
                    &[]
                } else {
                    unsafe { std::slice::from_raw_parts(name_info.rgRDN, name_info.cRDN as usize) }
                };
                for rdn in rdns {
                    let attrs = if rdn.cRDNAttr == 0 || rdn.rgRDNAttr.is_null() {
                        &[]
                    } else {
                        unsafe { std::slice::from_raw_parts(rdn.rgRDNAttr, rdn.cRDNAttr as usize) }
                    };
                    for attr in attrs {
                        if attr.pszObjId.is_null() || attr.Value.pbData.is_null() || attr.Value.cbData < 2 {
                            continue;
                        }
                        let oid = unsafe { CStr::from_ptr(attr.pszObjId.cast()) };
                        if oid != email_oid {
                            continue;
                        }
                        let bytes = unsafe { std::slice::from_raw_parts(attr.Value.pbData, attr.Value.cbData as usize) };
                        let units: Vec<u16> = bytes.chunks_exact(2).map(|c| u16::from_le_bytes([c[0], c[1]])).collect();
                        let trimmed = units.strip_suffix(&[0]).unwrap_or(&units);
                        let addr = String::from_utf16_lossy(trimmed).trim().to_string();
                        if !addr.is_empty() {
                            push_unique_email(&mut out, addr);
                        }
                    }
                }
            }
        }

        out
    }

    fn read_pwstr(ptr: *const u16) -> Option<String> {
        if ptr.is_null() {
            return None;
        }
        let mut len = 0usize;
        unsafe {
            while *ptr.add(len) != 0 {
                len += 1;
            }
            let slice = std::slice::from_raw_parts(ptr, len);
            let s = String::from_utf16_lossy(slice).trim().to_string();
            (!s.is_empty()).then_some(s)
        }
    }

    fn push_unique_email(out: &mut Vec<String>, addr: String) {
        if !out.iter().any(|existing| existing.eq_ignore_ascii_case(&addr)) {
            out.push(addr);
        }
    }

    #[cfg(test)]
    pub(super) mod test_support {
        use super::*;
        use base64::Engine;
        use base64::engine::general_purpose::STANDARD;
        use windows_sys::Win32::Foundation::{GetLastError, SYSTEMTIME};
        use windows_sys::Win32::Security::Cryptography::{
            BCRYPT_RSA_ALGORITHM, CERT_ALT_NAME_ENTRY, CERT_ALT_NAME_ENTRY_0, CERT_CHAIN_ENGINE_CONFIG,
            CERT_CREATE_SELFSIGN_NO_KEY_INFO, CERT_EXTENSION, CERT_EXTENSIONS, CERT_KEY_CONTEXT, CERT_KEY_CONTEXT_0,
            CERT_KEY_CONTEXT_PROP_ID, CERT_NCRYPT_KEY_SPEC, CERT_STORE_ADD_USE_EXISTING, CERT_STORE_PROV_MEMORY,
            CERT_X500_NAME_STR, CRYPT_ALGORITHM_IDENTIFIER, CRYPT_INTEGER_BLOB, CRYPT_SIGN_MESSAGE_PARA,
            CertAddEncodedCertificateToStore, CertCreateCertificateChainEngine, CertCreateSelfSignCertificate,
            CertFreeCertificateChainEngine, CertSetCertificateContextProperty, CertStrToNameW, CryptEncodeObjectEx,
            CryptSignMessage, MS_KEY_STORAGE_PROVIDER, NCRYPT_KEY_HANDLE, NCRYPT_PROV_HANDLE, NCryptCreatePersistedKey,
            NCryptFinalizeKey, NCryptFreeObject, NCryptOpenStorageProvider, X509_ENHANCED_KEY_USAGE,
            szOID_ENHANCED_KEY_USAGE, szOID_NIST_sha256, szOID_RSA_SHA256RSA,
        };

        struct ChainEngine(HCERTCHAINENGINE);

        impl Drop for ChainEngine {
            fn drop(&mut self) {
                unsafe {
                    CertFreeCertificateChainEngine(self.0);
                }
            }
        }

        struct NCryptObj(usize);

        impl Drop for NCryptObj {
            fn drop(&mut self) {
                unsafe {
                    NCryptFreeObject(self.0);
                }
            }
        }

        pub(crate) struct TestSigner {
            cert: CertContext,
            _key: NCryptObj,
            _prov: NCryptObj,
        }

        impl TestSigner {
            /// Creates an ephemeral in-memory self-signed certificate without
            /// writing any key container or certificate to Windows stores.
            pub(crate) fn create(
                subject: &str,
                san_emails: &[&str],
                eku_oids: &[PCSTR],
                not_before: Option<SYSTEMTIME>,
                not_after: Option<SYSTEMTIME>,
            ) -> Self {
                let mut hprov: NCRYPT_PROV_HANDLE = 0;
                let rc = unsafe { NCryptOpenStorageProvider(&raw mut hprov, MS_KEY_STORAGE_PROVIDER, 0) };
                assert_eq!(rc, 0, "NCryptOpenStorageProvider failed: 0x{:08x}", rc as u32);
                let prov = NCryptObj(hprov);

                let mut hkey: NCRYPT_KEY_HANDLE = 0;
                // Passing NULL for pszKeyName creates an ephemeral in-memory key.
                let rc = unsafe { NCryptCreatePersistedKey(prov.0, &raw mut hkey, BCRYPT_RSA_ALGORITHM, ptr::null(), 0, 0) };
                assert_eq!(rc, 0, "NCryptCreatePersistedKey failed: 0x{:08x}", rc as u32);
                let key = NCryptObj(hkey);

                let rc = unsafe { NCryptFinalizeKey(key.0, 0) };
                assert_eq!(rc, 0, "NCryptFinalizeKey failed: 0x{:08x}", rc as u32);

                let subject_w: Vec<u16> = subject.encode_utf16().chain(std::iter::once(0)).collect();
                let mut subject_len = 0u32;
                assert_ne!(
                    unsafe {
                        CertStrToNameW(
                            X509_ASN_ENCODING,
                            subject_w.as_ptr(),
                            CERT_X500_NAME_STR,
                            ptr::null(),
                            ptr::null_mut(),
                            &raw mut subject_len,
                            ptr::null_mut(),
                        )
                    },
                    0,
                    "CertStrToNameW size failed"
                );
                let mut subject_der = vec![0u8; subject_len as usize];
                assert_ne!(
                    unsafe {
                        CertStrToNameW(
                            X509_ASN_ENCODING,
                            subject_w.as_ptr(),
                            CERT_X500_NAME_STR,
                            ptr::null(),
                            subject_der.as_mut_ptr(),
                            &raw mut subject_len,
                            ptr::null_mut(),
                        )
                    },
                    0,
                    "CertStrToNameW encode failed"
                );
                let subject_blob = CRYPT_INTEGER_BLOB { cbData: subject_len, pbData: subject_der.as_mut_ptr() };

                let mut encoded_exts: Vec<(PCSTR, Vec<u8>)> = Vec::new();

                if !san_emails.is_empty() {
                    let mut wide_emails: Vec<Vec<u16>> =
                        san_emails.iter().map(|e| e.encode_utf16().chain(std::iter::once(0)).collect()).collect();
                    let mut entries: Vec<CERT_ALT_NAME_ENTRY> = wide_emails
                        .iter_mut()
                        .map(|w| CERT_ALT_NAME_ENTRY {
                            dwAltNameChoice: CERT_ALT_NAME_RFC822_NAME,
                            Anonymous: CERT_ALT_NAME_ENTRY_0 { pwszRfc822Name: w.as_mut_ptr() },
                        })
                        .collect();
                    let alt = CERT_ALT_NAME_INFO { cAltEntry: entries.len() as u32, rgAltEntry: entries.as_mut_ptr() };
                    encoded_exts.push((szOID_SUBJECT_ALT_NAME2, encode_object(X509_ALTERNATE_NAME, (&raw const alt).cast())));
                }

                if !eku_oids.is_empty() {
                    let mut oids: Vec<*mut u8> = eku_oids.iter().map(|&o| o as *mut u8).collect();
                    let usage = CTL_USAGE { cUsageIdentifier: oids.len() as u32, rgpszUsageIdentifier: oids.as_mut_ptr() };
                    encoded_exts.push((szOID_ENHANCED_KEY_USAGE, encode_object(X509_ENHANCED_KEY_USAGE, (&raw const usage).cast())));
                }

                let mut ext_structs: Vec<CERT_EXTENSION> = encoded_exts
                    .iter_mut()
                    .map(|(oid, bytes)| CERT_EXTENSION {
                        pszObjId: *oid as *mut u8,
                        fCritical: 0,
                        Value: CRYPT_INTEGER_BLOB { cbData: bytes.len() as u32, pbData: bytes.as_mut_ptr() },
                    })
                    .collect();
                let exts = CERT_EXTENSIONS {
                    cExtension: ext_structs.len() as u32,
                    rgExtension: if ext_structs.is_empty() { ptr::null_mut() } else { ext_structs.as_mut_ptr() },
                };

                let sig_alg = CRYPT_ALGORITHM_IDENTIFIER {
                    pszObjId: szOID_RSA_SHA256RSA as *mut u8,
                    Parameters: CRYPT_INTEGER_BLOB { cbData: 0, pbData: ptr::null_mut() },
                };
                let start_ptr = not_before.as_ref().map_or(ptr::null(), |t| t as *const SYSTEMTIME);
                let end_ptr = not_after.as_ref().map_or(ptr::null(), |t| t as *const SYSTEMTIME);
                let exts_ptr = if ext_structs.is_empty() { ptr::null() } else { &raw const exts };

                let ctx = unsafe {
                    CertCreateSelfSignCertificate(
                        key.0,
                        &raw const subject_blob,
                        CERT_CREATE_SELFSIGN_NO_KEY_INFO,
                        ptr::null(),
                        &raw const sig_alg,
                        start_ptr,
                        end_ptr,
                        exts_ptr,
                    )
                };
                assert!(!ctx.is_null(), "CertCreateSelfSignCertificate failed: 0x{:08x}", unsafe { GetLastError() });
                let cert = CertContext(ctx);

                let key_ctx = CERT_KEY_CONTEXT {
                    cbSize: size_of::<CERT_KEY_CONTEXT>() as u32,
                    Anonymous: CERT_KEY_CONTEXT_0 { hNCryptKey: key.0 },
                    dwKeySpec: CERT_NCRYPT_KEY_SPEC,
                };
                assert_ne!(
                    unsafe { CertSetCertificateContextProperty(cert.0, CERT_KEY_CONTEXT_PROP_ID, 0, (&raw const key_ctx).cast()) },
                    0,
                    "CertSetCertificateContextProperty failed"
                );

                Self { cert, _key: key, _prov: prov }
            }

            pub(crate) fn der(&self) -> Vec<u8> {
                unsafe { std::slice::from_raw_parts((*self.cert.0).pbCertEncoded, (*self.cert.0).cbCertEncoded as usize).to_vec() }
            }

            pub(crate) fn sign_cms(&self, content: &[u8], detached: bool) -> Vec<u8> {
                let mut msg_cert = self.cert.0 as *mut CERT_CONTEXT;
                let para = CRYPT_SIGN_MESSAGE_PARA {
                    cbSize: size_of::<CRYPT_SIGN_MESSAGE_PARA>() as u32,
                    dwMsgEncodingType: ENCODING,
                    pSigningCert: self.cert.0,
                    HashAlgorithm: CRYPT_ALGORITHM_IDENTIFIER {
                        pszObjId: szOID_NIST_sha256 as *mut u8,
                        Parameters: CRYPT_INTEGER_BLOB { cbData: 0, pbData: ptr::null_mut() },
                    },
                    cMsgCert: 1,
                    rgpMsgCert: &raw mut msg_cert,
                    ..unsafe { zeroed() }
                };
                let to_sign = [content.as_ptr()];
                let to_sign_len = [content.len() as u32];
                let mut out_len = 0u32;
                assert_ne!(
                    unsafe {
                        CryptSignMessage(
                            &raw const para,
                            i32::from(detached),
                            1,
                            to_sign.as_ptr(),
                            to_sign_len.as_ptr(),
                            ptr::null_mut(),
                            &raw mut out_len,
                        )
                    },
                    0,
                    "CryptSignMessage size failed"
                );
                let mut out = vec![0u8; out_len as usize];
                assert_ne!(
                    unsafe {
                        CryptSignMessage(
                            &raw const para,
                            i32::from(detached),
                            1,
                            to_sign.as_ptr(),
                            to_sign_len.as_ptr(),
                            out.as_mut_ptr(),
                            &raw mut out_len,
                        )
                    },
                    0,
                    "CryptSignMessage failed"
                );
                out.truncate(out_len as usize);
                out
            }

            pub(crate) fn clear_signed_email(&self, from: &str, inner_mime: &str) -> Vec<u8> {
                let inner_crlf = super::super::crlf(inner_mime.as_bytes());
                let sig_der = self.sign_cms(&inner_crlf, true);
                let sig_b64 = STANDARD.encode(&sig_der);
                let mut out = Vec::new();
                out.extend_from_slice(
                    format!(
                        "From: {from}\r\nTo: reader@example.com\r\nSubject: Windows Clear Test\r\nMIME-Version: 1.0\r\n\
                         Content-Type: multipart/signed; protocol=\"application/pkcs7-signature\"; micalg=\"sha-256\"; boundary=\"winbound\"\r\n\r\n\
                         --winbound\r\n"
                    )
                    .as_bytes(),
                );
                out.extend_from_slice(&inner_crlf);
                out.extend_from_slice(
                    format!(
                        "\r\n--winbound\r\nContent-Type: application/pkcs7-signature; name=\"smime.p7s\"\r\n\
                         Content-Transfer-Encoding: base64\r\nContent-Disposition: attachment; filename=\"smime.p7s\"\r\n\r\n\
                         {sig_b64}\r\n--winbound--\r\n"
                    )
                    .as_bytes(),
                );
                out
            }

            pub(crate) fn opaque_signed_email(&self, from: &str, inner_mime: &str) -> Vec<u8> {
                let inner_crlf = super::super::crlf(inner_mime.as_bytes());
                let der = self.sign_cms(&inner_crlf, false);
                let b64 = STANDARD.encode(&der);
                format!(
                    "From: {from}\r\nTo: reader@example.com\r\nSubject: Windows Opaque Test\r\nMIME-Version: 1.0\r\n\
                     Content-Type: application/pkcs7-mime; smime-type=signed-data; name=\"smime.p7m\"\r\n\
                     Content-Transfer-Encoding: base64\r\nContent-Disposition: attachment; filename=\"smime.p7m\"\r\n\r\n\
                     {b64}\r\n"
                )
                .into_bytes()
            }
        }

        fn encode_object(struct_type: PCSTR, value: *const c_void) -> Vec<u8> {
            let mut len = 0u32;
            assert_ne!(
                unsafe { CryptEncodeObjectEx(X509_ASN_ENCODING, struct_type, value, 0, ptr::null(), ptr::null_mut(), &raw mut len) },
                0,
                "CryptEncodeObjectEx size failed"
            );
            let mut out = vec![0u8; len as usize];
            assert_ne!(
                unsafe { CryptEncodeObjectEx(X509_ASN_ENCODING, struct_type, value, 0, ptr::null(), out.as_mut_ptr().cast(), &raw mut len) },
                0,
                "CryptEncodeObjectEx failed"
            );
            out.truncate(len as usize);
            out
        }

        /// Runs `inspect` against an isolated in-memory trust store containing
        /// only `root_certs_der` as exclusive trust anchors.
        pub(crate) fn inspect_with_trust_anchors(raw: &[u8], from_addr: &str, root_certs_der: &[&[u8]]) -> Protection {
            let store_handle = unsafe { CertOpenStore(CERT_STORE_PROV_MEMORY, 0, 0, 0, ptr::null()) };
            assert!(!store_handle.is_null(), "CertOpenStore(MEMORY) failed");
            let root_store = CertStore(store_handle);

            for der in root_certs_der {
                assert_ne!(
                    unsafe {
                        CertAddEncodedCertificateToStore(
                            root_store.0,
                            ENCODING,
                            der.as_ptr(),
                            der.len() as u32,
                            CERT_STORE_ADD_USE_EXISTING,
                            ptr::null_mut(),
                        )
                    },
                    0,
                    "CertAddEncodedCertificateToStore failed"
                );
            }

            let config = CERT_CHAIN_ENGINE_CONFIG {
                cbSize: size_of::<CERT_CHAIN_ENGINE_CONFIG>() as u32,
                dwFlags: CERT_CHAIN_DISABLE_AUTH_ROOT_AUTO_UPDATE,
                hExclusiveRoot: root_store.0,
                ..unsafe { zeroed() }
            };
            let mut engine_handle = ptr::null_mut();
            assert_ne!(
                unsafe { CertCreateCertificateChainEngine(&raw const config, &raw mut engine_handle) },
                0,
                "CertCreateCertificateChainEngine failed"
            );
            let engine = ChainEngine(engine_handle);

            inspect_with_engine(raw, from_addr, engine.0)
        }
    }
}

impl Protection {
    /// One sentence for the reader and the CLI. `None` for unprotected mail.
    pub fn detail(&self) -> Option<String> {
        match self {
            Protection::None => None,
            Protection::Encrypted => Some("This message is encrypted. Jolta can't open encrypted mail yet.".into()),
            Protection::Signed(s) => Some(match &s.verdict {
                #[cfg(target_os = "windows")]
                Verdict::Trusted => format!("Signed by {}. Certificate trusted by Windows.", s.signer()),
                #[cfg(not(target_os = "windows"))]
                Verdict::Trusted => format!("Signed by {}. Certificate trusted by macOS.", s.signer()),
                Verdict::Untrusted { reason } => format!("Signed by {}. {}", s.signer(), s.untrusted(reason)),
                Verdict::OtherSender => format!("Signed by {}, not the sender.", s.signer()),
                Verdict::Altered => "The message changed after it was signed, or the signature is damaged.".into(),
            }),
        }
    }
}

impl Signature {
    fn signer(&self) -> String {
        match (&self.signer_name, &self.signer_email) {
            (Some(n), Some(e)) => format!("{n} <{e}>"),
            (None, Some(e)) => e.clone(),
            (Some(n), None) => n.clone(),
            (None, None) => "a certificate without an address".into(),
        }
    }

    /// macOS says `“Name” certificate is revoked`; the name is the signer's
    /// own certificate or one in its chain, such as a blocked intermediate.
    fn untrusted(&self, reason: &str) -> String {
        let Some((name, rest)) = reason.strip_prefix('“').and_then(|r| r.split_once("” certificate ")) else {
            return format!("The certificate isn't trusted: {reason}.");
        };
        let own = [&self.signer_name, &self.signer_email].iter().any(|n| n.as_deref().is_some_and(|n| n.eq_ignore_ascii_case(name)));
        if own { format!("The certificate {rest}.") } else { format!("The certificate “{name}” in its chain {rest}.") }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::render::attachments;

    const CLEAR: &[u8] = include_bytes!("../../../tests/fixtures/smime/clear-signed.eml");
    #[cfg(any(target_os = "macos", target_os = "windows"))]
    const ALTERED: &[u8] = include_bytes!("../../../tests/fixtures/smime/clear-signed-altered.eml");
    #[cfg(any(target_os = "macos", target_os = "windows"))]
    const OTHER_FROM: &[u8] = include_bytes!("../../../tests/fixtures/smime/clear-signed-other-from.eml");
    const OPAQUE: &[u8] = include_bytes!("../../../tests/fixtures/smime/opaque-signed.eml");
    const ENCRYPTED: &[u8] = include_bytes!("../../../tests/fixtures/smime/encrypted.eml");
    const PGP: &[u8] = include_bytes!("../../../tests/fixtures/smime/pgp-signed.eml");

    fn names(raw: &[u8]) -> Vec<String> {
        attachments(raw).into_iter().map(|a| a.name).collect()
    }

    fn without_smime_type(raw: &[u8]) -> Vec<u8> {
        String::from_utf8_lossy(raw).replace(" smime-type=signed-data;", "").replace(" smime-type=enveloped-data;", "").into_bytes()
    }

    #[cfg(any(target_os = "macos", target_os = "windows"))]
    fn untrusted(p: Protection) -> Signature {
        match p {
            Protection::Signed(s @ Signature { verdict: Verdict::Untrusted { .. }, .. }) => s,
            other => panic!("expected an intact signature from an untrusted CA, got {other:?}"),
        }
    }

    #[cfg(any(target_os = "macos", target_os = "windows"))]
    #[test]
    fn clear_signed_shows_the_signed_entity_and_its_signer() {
        let s = untrusted(inspect(CLEAR, "signer@example.com"));
        assert_eq!(s.signer_email.as_deref(), Some("signer@example.com"));
        assert_eq!(s.signer_name.as_deref(), Some("Test Signer"));
        assert_eq!(names(CLEAR), ["notes.txt"], "the signature is not an attachment");
        let (envelope, body) = crate::mime::parse_full(CLEAR, String::new());
        assert_eq!(envelope.subject, "Clear-signed numbers");
        assert!(body.text.contains("quarterly numbers"), "{}", body.text);
    }

    #[cfg(not(any(target_os = "macos", target_os = "windows")))]
    #[test]
    fn clear_signed_is_readable_and_marked_unverified_off_macos() {
        assert!(matches!(inspect(CLEAR, "signer@example.com"), Protection::Signed(Signature { verdict: Verdict::Untrusted { .. }, .. })));
        assert!(matches!(inspect(OPAQUE, "signer@example.com"), Protection::Signed(Signature { verdict: Verdict::Untrusted { .. }, .. })));
        assert_eq!(names(CLEAR), ["notes.txt"], "the signature is not an attachment");
        let (envelope, body) = crate::mime::parse_full(CLEAR, String::new());
        assert_eq!(envelope.subject, "Clear-signed numbers");
        assert!(body.text.contains("quarterly numbers"), "{}", body.text);
    }

    #[cfg(any(target_os = "macos", target_os = "windows"))]
    #[test]
    fn one_changed_byte_breaks_the_signature() {
        assert_eq!(
            inspect(ALTERED, "signer@example.com"),
            Protection::Signed(Signature {
                signer_email: Some("signer@example.com".into()),
                signer_name: Some("Test Signer".into()),
                verdict: Verdict::Altered
            })
        );
    }

    #[cfg(any(target_os = "macos", target_os = "windows"))]
    #[test]
    fn an_untrusted_certificate_for_another_address_stays_untrusted() {
        untrusted(inspect(OTHER_FROM, "other@example.com"));
    }

    #[test]
    fn a_trusted_certificate_must_name_the_sender() {
        let certs = ["signer@example.com".to_string()];
        assert_eq!(verdict(Ok(()), &certs, "Signer@Example.com"), Verdict::Trusted);
        assert_eq!(verdict(Ok(()), &certs, "other@example.com"), Verdict::OtherSender);
        assert_eq!(verdict(Ok(()), &[], "signer@example.com"), Verdict::OtherSender);
        assert_eq!(
            verdict(Err("expired".into()), &certs, "other@example.com"),
            Verdict::Untrusted { reason: "expired".into() }
        );
    }

    #[cfg(any(target_os = "macos", target_os = "windows"))]
    #[test]
    fn opaque_signed_mail_shows_its_inner_body() {
        for raw in [OPAQUE.to_vec(), without_smime_type(OPAQUE)] {
            let s = untrusted(inspect(&raw, "signer@example.com"));
            assert_eq!(s.signer_email.as_deref(), Some("signer@example.com"));
            assert_eq!(names(&raw), ["notes.txt"], "no smime.p7m");
            assert!(!String::from_utf8_lossy(&readable(&raw)).contains("smime.p7m"), "the outer Content-Disposition is gone");
            let (envelope, body) = crate::mime::parse_full(&raw, String::new());
            assert_eq!(envelope.from_addr, "signer@example.com");
            assert!(body.text.contains("quarterly numbers"), "{}", body.text);
        }
    }

    #[test]
    fn encrypted_mail_keeps_its_attachment() {
        for raw in [ENCRYPTED.to_vec(), without_smime_type(ENCRYPTED)] {
            assert_eq!(inspect(&raw, "signer@example.com"), Protection::Encrypted);
            assert!(matches!(readable(&raw), Cow::Borrowed(_)));
            assert_eq!(names(&raw), ["smime.p7m"]);
        }
    }

    #[test]
    fn pgp_signed_mail_is_left_alone() {
        assert_eq!(inspect(PGP, "signer@example.com"), Protection::None);
        assert!(matches!(readable(PGP), Cow::Borrowed(b) if b == PGP));
        assert_eq!(names(PGP), ["signature.asc"]);
    }

    /// The body of a message's last base64 part: its signature.
    #[cfg(any(target_os = "macos", target_os = "windows"))]
    fn signature_body(raw: &str) -> &str {
        let part = raw.rsplit_once("Content-Transfer-Encoding: base64").unwrap().1;
        let body = part.split_once("\n\n").unwrap().1;
        body.split("\n------").next().unwrap()
    }

    #[cfg(any(target_os = "macos", target_os = "windows"))]
    #[test]
    fn a_signature_carrying_its_own_content_does_not_vouch_for_the_text_beside_it() {
        let (clear, opaque) = (String::from_utf8_lossy(CLEAR), String::from_utf8_lossy(OPAQUE));
        let replay = clear.replace(signature_body(&clear), signature_body(&opaque)).replace("costs flat", "costs down");
        assert_ne!(replay, clear);
        assert!(
            matches!(inspect(replay.as_bytes(), "signer@example.com"), Protection::Signed(Signature { verdict: Verdict::Altered, .. })),
            "{:?}",
            inspect(replay.as_bytes(), "signer@example.com")
        );
    }

    #[cfg(any(target_os = "macos", target_os = "windows"))]
    #[test]
    fn untrusted_reasons_read_as_one_sentence() {
        let s = untrusted(inspect(CLEAR, "signer@example.com"));
        assert_eq!(
            Protection::Signed(s.clone()).detail().unwrap(),
            "Signed by Test Signer <signer@example.com>. The certificate is not trusted."
        );
        assert_eq!(s.untrusted("“Some CA” certificate is blocked"), "The certificate “Some CA” in its chain is blocked.");
        assert_eq!(s.untrusted("“signer@example.com” certificate is revoked"), "The certificate is revoked.");
        assert_eq!(s.untrusted("no certificate"), "The certificate isn't trusted: no certificate.");
    }

    #[test]
    fn signed_text_uses_crlf_line_ends() {
        assert_eq!(crlf(b"a\nb\r\nc\n"), b"a\r\nb\r\nc\r\n");
    }

    #[cfg(target_os = "windows")]
    mod windows_tests {
        use super::*;
        use crate::smime::win::test_support::{TestSigner, inspect_with_trust_anchors};
        use windows_sys::Win32::Foundation::SYSTEMTIME;
        use windows_sys::Win32::Security::Cryptography::{szOID_PKIX_KP_EMAIL_PROTECTION, szOID_PKIX_KP_SERVER_AUTH};

        const INNER: &str = "Content-Type: text/plain; charset=utf-8\r\n\r\nTrusted Windows S/MIME body.\r\n";

        #[test]
        fn windows_trusted_clear_and_opaque_signatures_verify_with_trust_anchor() {
            let signer = TestSigner::create(
                "CN=Windows Signer, E=win-signer@example.com",
                &["win-signer@example.com"],
                &[szOID_PKIX_KP_EMAIL_PROTECTION],
                None,
                None,
            );
            let root_der = signer.der();

            let clear = signer.clear_signed_email("Windows Signer <win-signer@example.com>", INNER);
            let verified = inspect_with_trust_anchors(&clear, "win-signer@example.com", &[&root_der]);
            assert_eq!(
                verified,
                Protection::Signed(Signature {
                    signer_email: Some("win-signer@example.com".into()),
                    signer_name: Some("Windows Signer".into()),
                    verdict: Verdict::Trusted,
                })
            );
            assert_eq!(
                verified.detail().as_deref(),
                Some("Signed by Windows Signer <win-signer@example.com>. Certificate trusted by Windows.")
            );

            // Trusted cert but different From address -> OtherSender.
            let other_sender = inspect_with_trust_anchors(&clear, "someone-else@example.com", &[&root_der]);
            assert_eq!(
                other_sender,
                Protection::Signed(Signature {
                    signer_email: Some("win-signer@example.com".into()),
                    signer_name: Some("Windows Signer".into()),
                    verdict: Verdict::OtherSender,
                })
            );

            // Without trust anchor (system store) -> Untrusted.
            untrusted(inspect(&clear, "win-signer@example.com"));

            // Altered byte -> Altered (preserving signer identity).
            let altered = String::from_utf8(clear.clone()).unwrap().replace("Trusted Windows", "Tampered Windows").into_bytes();
            assert_eq!(
                inspect_with_trust_anchors(&altered, "win-signer@example.com", &[&root_der]),
                Protection::Signed(Signature {
                    signer_email: Some("win-signer@example.com".into()),
                    signer_name: Some("Windows Signer".into()),
                    verdict: Verdict::Altered,
                })
            );

            // Opaque signed mail -> Trusted + inner text readable.
            let opaque = signer.opaque_signed_email("Windows Signer <win-signer@example.com>", INNER);
            let opaque_res = inspect_with_trust_anchors(&opaque, "win-signer@example.com", &[&root_der]);
            assert_eq!(opaque_res, verified);
            let (_env, body) = crate::mime::parse_full(&opaque, String::new());
            assert!(body.text.contains("Trusted Windows S/MIME body."), "{}", body.text);
        }

        #[test]
        fn windows_expired_certificate_is_untrusted() {
            let start = SYSTEMTIME { wYear: 2020, wMonth: 1, wDayOfWeek: 3, wDay: 1, wHour: 0, wMinute: 0, wSecond: 0, wMilliseconds: 0 };
            let end = SYSTEMTIME { wYear: 2021, wMonth: 1, wDayOfWeek: 5, wDay: 1, wHour: 0, wMinute: 0, wSecond: 0, wMilliseconds: 0 };
            let signer = TestSigner::create(
                "CN=Expired Signer, E=expired@example.com",
                &["expired@example.com"],
                &[szOID_PKIX_KP_EMAIL_PROTECTION],
                Some(start),
                Some(end),
            );
            let root_der = signer.der();
            let clear = signer.clear_signed_email("Expired Signer <expired@example.com>", INNER);

            let sig = untrusted(inspect_with_trust_anchors(&clear, "expired@example.com", &[&root_der]));
            assert_eq!(
                Protection::Signed(sig).detail().as_deref(),
                Some("Signed by Expired Signer <expired@example.com>. The certificate is expired.")
            );
        }

        #[test]
        fn windows_wrong_eku_certificate_is_untrusted() {
            let signer = TestSigner::create(
                "CN=TLS Server, E=server@example.com",
                &["server@example.com"],
                &[szOID_PKIX_KP_SERVER_AUTH],
                None,
                None,
            );
            let root_der = signer.der();
            let clear = signer.clear_signed_email("TLS Server <server@example.com>", INNER);

            let sig = untrusted(inspect_with_trust_anchors(&clear, "server@example.com", &[&root_der]));
            assert_eq!(
                Protection::Signed(sig).detail().as_deref(),
                Some("Signed by TLS Server <server@example.com>. The certificate is not valid for S/MIME.")
            );
        }

        #[test]
        fn windows_san_rfc822_matches_without_subject_email_rdn() {
            let signer = TestSigner::create(
                "CN=SAN Only Signer",
                &["alias@example.com", "primary@example.com"],
                &[szOID_PKIX_KP_EMAIL_PROTECTION],
                None,
                None,
            );
            let root_der = signer.der();
            let clear = signer.clear_signed_email("SAN Only Signer <primary@example.com>", INNER);

            assert_eq!(
                inspect_with_trust_anchors(&clear, "PRIMARY@EXAMPLE.COM", &[&root_der]),
                Protection::Signed(Signature {
                    signer_email: Some("primary@example.com".into()),
                    signer_name: Some("SAN Only Signer".into()),
                    verdict: Verdict::Trusted,
                })
            );
        }

        #[test]
        fn windows_subject_email_matches_without_san() {
            let signer = TestSigner::create(
                "CN=Subject Email Signer, E=subject-only@example.com",
                &[],
                &[szOID_PKIX_KP_EMAIL_PROTECTION],
                None,
                None,
            );
            let root_der = signer.der();
            let clear = signer.clear_signed_email("Subject Email Signer <subject-only@example.com>", INNER);

            assert_eq!(
                inspect_with_trust_anchors(&clear, "subject-only@example.com", &[&root_der]),
                Protection::Signed(Signature {
                    signer_email: Some("subject-only@example.com".into()),
                    signer_name: Some("Subject Email Signer".into()),
                    verdict: Verdict::Trusted,
                })
            );
        }
    }
}
