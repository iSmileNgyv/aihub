use std::{path::Path, time::Duration};

use anyhow::{Context, ensure};
use base64::{Engine, engine::general_purpose::STANDARD};
use ed25519_dalek::SigningKey;
use rand_core::OsRng;
use serde::{Deserialize, Serialize};
use tempfile::NamedTempFile;
use url::Url;
use zeroize::Zeroizing;

use crate::protocol::decode_key;

#[derive(Clone, Deserialize, Serialize)]
pub struct Config {
    pub runner_id: String,
    pub tenant_id: String,
    pub hub_url: Url,
    pub hub_signing_key: String,
    pub release_signing_key: String,
}

#[derive(Deserialize, Serialize)]
pub struct Host {
    pub os: String,
    pub arch: String,
    pub hostname: Option<String>,
}

impl Host {
    pub fn local() -> Self {
        Self {
            os: std::env::consts::OS.into(),
            arch: std::env::consts::ARCH.into(),
            hostname: sysinfo::System::host_name(),
        }
    }
}

#[derive(Deserialize, Serialize)]
pub struct EnrollRequest {
    pub enroll_token: Zeroizing<String>,
    pub public_key: String,
    pub kind: String,
    pub version: String,
    pub capabilities: Vec<String>,
    pub host: Host,
}

#[derive(Deserialize, Serialize)]
pub struct Enrollment {
    pub runner_id: String,
    pub tenant_id: String,
    pub hub_signing_key: String,
    pub release_signing_key: String,
}

/// Enroll a new identity and persist its key and configuration.
pub async fn enroll(
    directory: &Path,
    hub_url: Url,
    token: Zeroizing<String>,
    kind: &str,
    version: &str,
    capabilities: Vec<String>,
) -> anyhow::Result<Config> {
    let endpoint = endpoint(&hub_url, false)?;
    let mut directories = std::fs::DirBuilder::new();
    directories.recursive(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::DirBuilderExt;
        directories.mode(0o700);
    }
    directories.create(directory)?;
    let _lock = lock_directory(directory)?;
    let config_path = directory.join("config.json");
    let key_path = directory.join("identity.key");
    ensure!(!config_path.exists(), "Runner is already enrolled");
    // A key without a config may be left by an interrupted enrollment.
    let key = if key_path.exists() {
        read_key(&key_path)?
    } else {
        let key = SigningKey::generate(&mut OsRng);
        #[cfg(windows)]
        private_file(&key_path, &dpapi(key.as_bytes(), true)?)?;
        #[cfg(not(windows))]
        private_file(&key_path, key.as_bytes())?;
        key
    };
    let response = reqwest::Client::builder()
        .redirect(reqwest::redirect::Policy::none())
        .timeout(Duration::from_secs(30))
        .build()?
        .post(endpoint)
        .json(&EnrollRequest {
            enroll_token: token,
            public_key: STANDARD.encode(key.verifying_key().as_bytes()),
            kind: kind.into(),
            version: version.into(),
            capabilities,
            host: Host::local(),
        })
        .send()
        .await?
        .error_for_status()?
        .json::<Enrollment>()
        .await?;
    decode_key(&response.hub_signing_key)?;
    decode_key(&response.release_signing_key)?;
    let config = Config {
        runner_id: response.runner_id,
        tenant_id: response.tenant_id,
        hub_url,
        hub_signing_key: response.hub_signing_key,
        release_signing_key: response.release_signing_key,
    };
    private_file(&config_path, &serde_json::to_vec_pretty(&config)?)?;
    Ok(config)
}

const LOCK_WAIT: Duration = Duration::from_secs(3);

pub(crate) fn lock_directory(directory: &Path) -> anyhow::Result<std::fs::File> {
    let file = std::fs::OpenOptions::new()
        .write(true)
        .create(true)
        .truncate(false)
        .open(directory.join("runner.lock"))?;
    // A just-released lock can stay held for an instant by a concurrently forked
    // child that has not yet exec'd (and so not yet closed its inherited copy of
    // the descriptor). Treat contention as transient for a bounded time; a real
    // second instance still fails once the deadline passes.
    let deadline = std::time::Instant::now() + LOCK_WAIT;
    loop {
        match fs2::FileExt::try_lock_exclusive(&file) {
            Ok(()) => return Ok(file),
            Err(error)
                if error.kind() == fs2::lock_contended_error().kind()
                    && std::time::Instant::now() < deadline =>
            {
                std::thread::sleep(Duration::from_millis(10));
            }
            Err(error) => {
                return Err(error).context("Runner state directory is already in use");
            }
        }
    }
}

pub(crate) fn read_key(path: &Path) -> anyhow::Result<SigningKey> {
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        ensure!(
            std::fs::symlink_metadata(path)?.permissions().mode() & 0o777 == 0o600,
            "Runner key permissions must be 0600"
        );
    }
    let bytes = Zeroizing::new(std::fs::read(path)?);
    #[cfg(windows)]
    let bytes = dpapi(&bytes, false)?;
    Ok(SigningKey::from_bytes(
        bytes.as_slice().try_into().context("Invalid key length")?,
    ))
}

#[cfg(windows)]
fn dpapi(bytes: &[u8], protect: bool) -> anyhow::Result<Zeroizing<Vec<u8>>> {
    use std::{io, ptr, slice};
    use windows_sys::Win32::{
        Foundation::LocalFree,
        Security::Cryptography::{
            CRYPT_INTEGER_BLOB, CRYPTPROTECT_UI_FORBIDDEN, CryptProtectData, CryptUnprotectData,
        },
    };
    use zeroize::Zeroize;

    let input = CRYPT_INTEGER_BLOB {
        cbData: bytes.len().try_into()?,
        pbData: bytes.as_ptr().cast_mut(),
    };
    let mut output = CRYPT_INTEGER_BLOB {
        cbData: 0,
        pbData: ptr::null_mut(),
    };
    // DPAPI reads the input and returns a Windows-allocated output buffer.
    let ok = unsafe {
        if protect {
            CryptProtectData(
                &input,
                ptr::null(),
                ptr::null(),
                ptr::null(),
                ptr::null(),
                CRYPTPROTECT_UI_FORBIDDEN,
                &mut output,
            )
        } else {
            CryptUnprotectData(
                &input,
                ptr::null_mut(),
                ptr::null(),
                ptr::null(),
                ptr::null(),
                CRYPTPROTECT_UI_FORBIDDEN,
                &mut output,
            )
        }
    };
    if ok == 0 {
        return Err(io::Error::last_os_error().into());
    }
    if output.pbData.is_null() {
        anyhow::bail!("DPAPI returned an empty key");
    }
    // Scrub plaintext before giving the buffer back to Windows.
    let bytes = unsafe {
        let buffer = slice::from_raw_parts_mut(output.pbData, output.cbData as usize);
        let bytes = Zeroizing::new(buffer.to_vec());
        buffer.zeroize();
        LocalFree(output.pbData.cast());
        bytes
    };
    Ok(bytes)
}

fn private_file(path: &Path, contents: &[u8]) -> anyhow::Result<()> {
    use std::io::Write;
    let parent = path.parent().context("Missing state directory")?;
    let mut file = NamedTempFile::new_in(parent)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        file.as_file()
            .set_permissions(std::fs::Permissions::from_mode(0o600))?;
    }
    file.write_all(contents)?;
    file.as_file().sync_all()?;
    file.persist_noclobber(path)?;
    #[cfg(unix)]
    std::fs::File::open(parent)?.sync_all()?;
    Ok(())
}

pub(crate) fn endpoint(hub: &Url, websocket: bool) -> anyhow::Result<Url> {
    let mut url = hub.clone();
    let loopback = match hub.host() {
        Some(url::Host::Domain(domain)) => domain == "localhost",
        Some(url::Host::Ipv4(ip)) => ip.is_loopback(),
        Some(url::Host::Ipv6(ip)) => ip.is_loopback(),
        None => false,
    };
    ensure!(
        hub.username().is_empty() && hub.password().is_none(),
        "Hub URL contains credentials"
    );
    match (hub.scheme(), websocket) {
        ("https", true) => url
            .set_scheme("wss")
            .map_err(|()| anyhow::anyhow!("Invalid hub URL"))?,
        ("http", true) if loopback => url
            .set_scheme("ws")
            .map_err(|()| anyhow::anyhow!("Invalid hub URL"))?,
        ("https", false) => {}
        ("http", false) if loopback => {}
        _ => anyhow::bail!("Hub URL must use HTTPS (HTTP is allowed for loopback tests)"),
    }
    url.set_path(if websocket {
        "/runner/v1"
    } else {
        "/runner/v1/enroll"
    });
    url.set_query(None);
    url.set_fragment(None);
    Ok(url)
}
