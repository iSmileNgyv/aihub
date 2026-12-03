use std::{path::PathBuf, sync::Arc, time::Duration};

use anyhow::{Context, ensure};
use chrono::Utc;
use ed25519_dalek::SigningKey;
use reqwest::{Client, Method, Response, header};
use serde::Deserialize;
use sha2::{Digest, Sha256};
use tokio::{
    fs::File,
    io::{AsyncRead, AsyncReadExt, AsyncSeekExt, AsyncWriteExt},
};
use tokio_util::io::ReaderStream;

use crate::{
    Config, Url,
    identity::endpoint,
    protocol::{Blob, blob_payload, sha256_hex, sign},
};

const BLOBS_PATH: &str = "/runner/v1/blobs";

/// Transfers blobs using the enrolled runner identity.
#[derive(Clone)]
pub struct BlobClient {
    client: Client,
    base: Url,
    runner_id: String,
    key: Arc<SigningKey>,
    directory: PathBuf,
}

impl BlobClient {
    pub(crate) fn new(
        config: &Config,
        key: Arc<SigningKey>,
        directory: PathBuf,
    ) -> anyhow::Result<Self> {
        Ok(Self {
            client: Client::builder()
                .redirect(reqwest::redirect::Policy::none())
                .connect_timeout(Duration::from_secs(10))
                .read_timeout(Duration::from_secs(30))
                .build()?,
            base: endpoint(&config.hub_url, false)?,
            runner_id: config.runner_id.clone(),
            key,
            directory,
        })
    }

    /// Upload a snapshot of the stream, allocating an ID if the hub supplied none.
    pub async fn upload(
        &self,
        mut source: impl AsyncRead + Unpin,
        blob_id: Option<&str>,
    ) -> anyhow::Result<Blob> {
        let mut snapshot = self.scratch().await?;
        let mut hash = Sha256::new();
        let mut size = 0;
        let mut buffer = vec![0; 64 * 1024];
        loop {
            let count = source.read(&mut buffer).await?;
            if count == 0 {
                break;
            }
            let chunk = &buffer[..count];
            snapshot.write_all(chunk).await?;
            hash.update(chunk);
            size += count as u64;
        }
        snapshot.flush().await?;
        snapshot.rewind().await?;
        let sha256 = hex::encode(hash.finalize());
        let blob_id = match blob_id {
            Some(id) => id.to_owned(),
            None => self.allocate(size, &sha256).await?,
        };
        let path = blob_path(&blob_id)?;
        let response = self
            .request(Method::PUT, &path, &sha256)
            .header(header::CONTENT_LENGTH, size)
            .header(header::CONTENT_TYPE, "application/octet-stream")
            .body(reqwest::Body::wrap_stream(ReaderStream::new(snapshot)))
            .send()
            .await?;
        success(response)?;
        Ok(Blob {
            blob_id,
            size,
            sha256,
            content_type: None,
            name: None,
        })
    }

    /// Download and verify a blob before handing a rewound file to the caller.
    pub async fn download(&self, blob: &Blob) -> anyhow::Result<File> {
        let path = blob_path(&blob.blob_id)?;
        let mut response = success(
            self.request(Method::GET, &path, &sha256_hex(b""))
                .send()
                .await?,
        )?;
        let mut file = self.scratch().await?;
        let mut hash = Sha256::new();
        let mut size = 0;
        while let Some(chunk) = response.chunk().await? {
            size += chunk.len() as u64;
            ensure!(size <= blob.size, "Blob exceeds the declared size");
            hash.update(&chunk);
            file.write_all(&chunk).await?;
        }
        ensure!(size == blob.size, "Blob size mismatch");
        ensure!(
            hex::encode(hash.finalize()) == blob.sha256,
            "Blob SHA-256 mismatch"
        );
        file.flush().await?;
        file.rewind().await?;
        Ok(file)
    }

    /// Streams a project archive using the short-lived capability supplied by the Hub.
    pub async fn put_runtime_archive(&self, key: &str, file: File) -> anyhow::Result<()> {
        let size = file.metadata().await?.len();
        success(
            self.runtime_archive_request(Method::PUT, key)
                .header(header::CONTENT_LENGTH, size)
                .body(reqwest::Body::wrap_stream(ReaderStream::new(file)))
                .send()
                .await?,
        )?;
        Ok(())
    }

    pub async fn get_runtime_archive(&self, key: &str, limit: u64) -> anyhow::Result<File> {
        let mut response = success(
            self.runtime_archive_request(Method::GET, key)
                .send()
                .await?,
        )?;
        let mut file = self.scratch().await?;
        let mut size = 0;
        while let Some(chunk) = response.chunk().await? {
            size += chunk.len() as u64;
            ensure!(size <= limit, "Archive exceeds the size limit");
            file.write_all(&chunk).await?;
        }
        file.flush().await?;
        file.rewind().await?;
        Ok(file)
    }

    fn runtime_archive_request(&self, method: Method, key: &str) -> reqwest::RequestBuilder {
        let mut url = self.base.clone();
        url.set_path("/api/v1/runtime-archive-transfer");
        self.client
            .request(method, url)
            .header(header::AUTHORIZATION, format!("RunnerArchive {key}"))
    }

    async fn allocate(&self, size: u64, sha256: &str) -> anyhow::Result<String> {
        #[derive(Deserialize)]
        struct Allocation {
            blob_id: String,
        }
        let body = serde_json::to_vec(&serde_json::json!({ "size": size, "sha256": sha256 }))?;
        let response = self
            .request(Method::POST, BLOBS_PATH, &sha256_hex(&body))
            .header(header::CONTENT_TYPE, "application/json")
            .body(body)
            .send()
            .await?;
        Ok(success(response)?.json::<Allocation>().await?.blob_id)
    }

    fn request(&self, method: Method, path: &str, hash: &str) -> reqwest::RequestBuilder {
        let timestamp = Utc::now().timestamp().to_string();
        let payload = blob_payload(method.as_str(), path, &timestamp, hash);
        let authorization = format!(
            "Runner {}.{}.{}",
            self.runner_id,
            timestamp,
            sign(&self.key, &payload)
        );
        let mut url = self.base.clone();
        url.set_path(path);
        self.client
            .request(method, url)
            .header(header::AUTHORIZATION, authorization)
    }

    async fn scratch(&self) -> anyhow::Result<File> {
        let directory = self.directory.clone();
        let file = tokio::task::spawn_blocking(move || tempfile::tempfile_in(directory))
            .await
            .context("Blob scratch file task failed")??;
        Ok(File::from_std(file))
    }
}

fn success(response: Response) -> anyhow::Result<Response> {
    ensure!(
        response.status().is_success(),
        "Blob endpoint returned HTTP {}",
        response.status()
    );
    Ok(response)
}

fn blob_path(id: &str) -> anyhow::Result<String> {
    let (prefix, suffix) = id.split_once('_').context("Invalid blob ID")?;
    ensure!(
        !prefix.is_empty() && prefix.bytes().all(|byte| byte.is_ascii_lowercase())
            && suffix.len() == 26
            && suffix.bytes().all(|byte| matches!(byte, b'0'..=b'9' | b'A'..=b'H' | b'J'..=b'K' | b'M'..=b'N' | b'P'..=b'T' | b'V'..=b'Z')),
        "Invalid blob ID"
    );
    Ok(format!("{BLOBS_PATH}/{id}"))
}
