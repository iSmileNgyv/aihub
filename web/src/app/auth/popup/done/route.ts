/** Landing page of the login popup: tells the opener to refresh its session, then closes itself. */
export function GET() {
  return new Response(`<!doctype html><html><meta charset="utf-8"><title>OK</title>
<script>
try { window.opener && window.opener.postMessage({ type: "aihub:auth-complete" }, window.location.origin); } catch (e) {}
window.close();
</script><body style="font:14px system-ui;background:#0B0C0E;color:#E6E7EA;padding:24px">OK</body></html>`,
  { headers: { "Content-Type": "text/html; charset=utf-8", "Cache-Control": "no-store" } });
}
