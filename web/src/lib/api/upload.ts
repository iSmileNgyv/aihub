import { fetchClient, idempotencyKey, type Schemas } from "./client";

/** Contract: `POST /blobs` takes up to 25 MB; anything larger goes through `/blob-uploads` in parts. */
export const SINGLE_UPLOAD_LIMIT = 25 * 1024 * 1024;

export type UploadResult = { data: Schemas["Blob"]; error?: undefined } | { data?: undefined; error: unknown };

async function uploadInParts(file: File): Promise<UploadResult> {
  const session = await fetchClient.POST("/blob-uploads", {
    params: { header: { "Idempotency-Key": idempotencyKey() } },
    body: { filename: file.name, size: file.size, content_type: file.type || "application/octet-stream" },
  });
  if (session.error || !session.data?.upload_id) return { error: session.error };
  const { upload_id: uploadId, part_size: partSize = SINGLE_UPLOAD_LIMIT, parts = [] } = session.data;
  try {
    const etags: { number: number; etag: string }[] = [];
    for (const part of parts) {
      const number = part.number ?? etags.length + 1;
      const chunk = file.slice((number - 1) * partSize, number * partSize);
      // Pre-signed storage URL: no API auth headers.
      const response = await fetch(part.url ?? "", { method: "PUT", body: chunk });
      if (!response.ok) throw new Error(`part ${number}: ${response.status}`);
      etags.push({ number, etag: response.headers.get("ETag") ?? "" });
    }
    const done = await fetchClient.POST("/blob-uploads/{upload_id}/complete", { params: { path: { upload_id: uploadId } }, body: { parts: etags } });
    return done.data ? { data: done.data } : { error: done.error };
  } catch (error) {
    // Leave no half-finished session behind.
    await fetchClient.DELETE("/blob-uploads/{upload_id}", { params: { path: { upload_id: uploadId } } }).catch(() => undefined);
    return { error };
  }
}

/** Uploads one file and returns its Blob (blob_id for messages, projects, …). */
export async function uploadBlob(file: File): Promise<UploadResult> {
  if (file.size > SINGLE_UPLOAD_LIMIT) return uploadInParts(file);
  const form = new FormData();
  form.append("file", file);
  const { data, error } = await fetchClient.POST("/blobs", {
    params: { header: { "Idempotency-Key": idempotencyKey() } },
    body: form as never,
    bodySerializer: (body) => body as FormData,
  });
  return data ? { data } : { error };
}
