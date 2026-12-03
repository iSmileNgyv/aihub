use std::collections::HashMap;

use axum::{
    Json, Router,
    body::Bytes,
    extract::{DefaultBodyLimit, Path, State},
    http::{HeaderMap, Method, StatusCode, Uri, header},
    routing::{get, post},
};
use chrono::Utc;
use runner_sdk::protocol::{blob_payload, sha256_hex, verify};
use serde::Deserialize;
use std::sync::Arc;

use super::{RUNNER_ID, Shared};

const MAX_BODY: usize = 32 * 1024 * 1024;

#[derive(Default)]
pub(super) struct Blobs {
    next_id: u64,
    slots: HashMap<String, Slot>,
}

struct Slot {
    expected: Allocation,
    bytes: Option<Bytes>,
}

#[derive(Deserialize)]
struct Allocation {
    size: u64,
    sha256: String,
}

pub(super) fn routes() -> Router<Arc<Shared>> {
    Router::new()
        .route("/runner/v1/blobs", post(allocate))
        .route("/runner/v1/blobs/{id}", get(download).put(upload))
        .layer(DefaultBodyLimit::max(MAX_BODY))
}

async fn allocate(
    State(shared): State<Arc<Shared>>,
    uri: Uri,
    headers: HeaderMap,
    body: Bytes,
) -> Result<(StatusCode, Json<serde_json::Value>), StatusCode> {
    authorize(&shared, &headers, Method::POST, &uri, &body).await?;
    let expected: Allocation =
        serde_json::from_slice(&body).map_err(|_| StatusCode::BAD_REQUEST)?;
    if expected.size > MAX_BODY as u64 {
        return Err(StatusCode::PAYLOAD_TOO_LARGE);
    }
    let mut blobs = shared.blobs.lock().await;
    blobs.next_id += 1;
    let id = format!("blob_{:026}", blobs.next_id);
    blobs.slots.insert(
        id.clone(),
        Slot {
            expected,
            bytes: None,
        },
    );
    Ok((
        StatusCode::CREATED,
        Json(serde_json::json!({ "blob_id": id })),
    ))
}

async fn upload(
    State(shared): State<Arc<Shared>>,
    Path(id): Path<String>,
    uri: Uri,
    headers: HeaderMap,
    body: Bytes,
) -> Result<StatusCode, StatusCode> {
    let hash = authorize(&shared, &headers, Method::PUT, &uri, &body).await?;
    let mut blobs = shared.blobs.lock().await;
    let slot = blobs.slots.get_mut(&id).ok_or(StatusCode::NOT_FOUND)?;
    if body.len() as u64 != slot.expected.size || hash != slot.expected.sha256 {
        return Err(StatusCode::UNPROCESSABLE_ENTITY);
    }
    slot.bytes = Some(body);
    Ok(StatusCode::NO_CONTENT)
}

async fn download(
    State(shared): State<Arc<Shared>>,
    Path(id): Path<String>,
    uri: Uri,
    headers: HeaderMap,
    body: Bytes,
) -> Result<Bytes, StatusCode> {
    authorize(&shared, &headers, Method::GET, &uri, &body).await?;
    shared
        .blobs
        .lock()
        .await
        .slots
        .get(&id)
        .and_then(|slot| slot.bytes.clone())
        .ok_or(StatusCode::NOT_FOUND)
}

async fn authorize(
    shared: &Shared,
    headers: &HeaderMap,
    method: Method,
    uri: &Uri,
    body: &[u8],
) -> Result<String, StatusCode> {
    let denied = StatusCode::UNAUTHORIZED;
    let authorization = headers
        .get(header::AUTHORIZATION)
        .and_then(|value| value.to_str().ok())
        .and_then(|value| value.strip_prefix("Runner "))
        .ok_or(denied)?;
    let (runner_id, credentials) = authorization.split_once('.').ok_or(denied)?;
    let (timestamp, signature) = credentials.split_once('.').ok_or(denied)?;
    let unix_ts: i64 = timestamp.parse().map_err(|_| denied)?;
    if runner_id != RUNNER_ID || Utc::now().timestamp().abs_diff(unix_ts) > 60 {
        return Err(denied);
    }
    let key = shared.settings.lock().await.key.ok_or(denied)?;
    let hash = sha256_hex(body);
    let payload = blob_payload(method.as_str(), uri.path(), timestamp, &hash);
    verify(&key, &payload, signature).map_err(|_| denied)?;
    Ok(hash)
}
