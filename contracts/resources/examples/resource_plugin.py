"""Standalone signed resource plugin. Keep one cache directory and signing key per installation."""

import base64
from collections import defaultdict, deque
import hashlib
import hmac
from http.server import BaseHTTPRequestHandler, HTTPServer
import json
import os
from pathlib import Path
import re
import tempfile
import time
from urllib.error import URLError
from urllib.parse import urlencode, urlsplit
from urllib.request import HTTPRedirectHandler, Request, build_opener
from xml.etree import ElementTree


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, request, fp, code, msg, headers, newurl):
        return None


HTTP = build_opener(NoRedirect())
MAX_JPEG = 384 * 1024


def fetch(url, limit, headers=None):
    with HTTP.open(Request(url, headers=headers or {}), timeout=12) as response:
        result = response.read(limit + 1)
    if len(result) > limit:
        raise ValueError("response exceeds limit")
    return result


def figma_api(path, token, **query):
    if not token:
        raise ValueError("Figma token is required")
    url = f"https://api.figma.com/v1/{path}?{urlencode(query)}"
    return json.loads(fetch(url, 12 * 1024 * 1024, {"X-Figma-Token": token}))


def figma_index(upload, token):
    key = json.loads(upload)["file_key"]
    if not isinstance(key, str) or not re.fullmatch(r"[A-Za-z0-9]{5,80}", key):
        raise ValueError("invalid Figma file key")
    file = figma_api(f"files/{key}", token, depth=8)
    queue = deque([file["document"]])
    frames = {}
    while queue and len(frames) < 600:
        node = queue.popleft()
        queue.extend(node.get("children", []))
        if node.get("type") == "FRAME":
            frames[f"frame-{len(frames) + 1}"] = [node["id"], node.get("name", "Frame")[:180] or "Frame"]
    if not frames:
        raise ValueError("no frames in file")
    return {
        "file": key,
        "version": file["version"],
        "frames": frames,
        "index": {
            "summary": f"Figma design {file['name'][:170]}. {len(frames)} frames are indexed.",
            "parts": [{"key": part, "label": node[1], "query": True} for part, node in frames.items()],
        },
    }


def figma_read(snapshot, part, token, cache):
    node, label = snapshot["frames"][part]
    path = cache.with_suffix(f".{part}.jpg")
    if not path.exists():
        result = figma_api(f"images/{snapshot['file']}", token, ids=node,
                           version=snapshot["version"], format="jpg", scale=0.5)
        url = result["images"][node]
        target = urlsplit(url)
        host = target.hostname or ""
        if target.scheme != "https" or target.username or target.password or target.port not in (443, None) or not (
            host.endswith((".figma.com", ".figmausercontent.com")) or host == "figma-alpha-api.s3.us-west-2.amazonaws.com"
        ):
            raise ValueError("unexpected image host")
        image = fetch(url, MAX_JPEG)
        if not image.startswith(b"\xff\xd8\xff"):
            raise ValueError("invalid frame image")
        save(path, image)
    return {"key": part, "label": label, "jpeg_base64": base64.b64encode(path.read_bytes()).decode()}


def archimate_index(upload):
    # Exchange XML uses UTF-8. Reject DTDs and entities before parsing.
    xml = upload.decode("utf-8-sig")
    if re.search(r"<!\s*(?:DOCTYPE|ENTITY)", xml, re.I) or "\x00" in xml:
        raise ValueError("DTD and entities are unsupported")
    root = ElementTree.fromstring(xml)
    if root.tag.rsplit("}", 1)[-1] != "model":
        raise ValueError("expected an ArchiMate model")
    xsi = "{http://www.w3.org/2001/XMLSchema-instance}type"
    nodes = {}
    for element in root.iterfind(".//{*}elements/{*}element"):
        key = element.attrib["identifier"]
        title = element.findtext("{*}name") or key
        nodes[key] = [title[:180], element.get(xsi, "Element")]
    edges = [[edge.attrib["source"], edge.attrib["target"], edge.get(xsi, "Relationship")]
             for edge in root.iterfind(".//{*}relationships/{*}relationship")]
    if not nodes:
        raise ValueError("the model has no elements")
    title = root.findtext("{*}name") or "ArchiMate exchange model"
    return {"nodes": nodes, "edges": edges, "index": {
        "summary": f"{title[:170]}. The model has {len(nodes)} elements and {len(edges)} relationships.",
        "parts": [{"key": "graph", "label": "Related elements", "query": True}],
    }}


def archimate_read(snapshot, query):
    name, hops = query["element"], query.get("hops", 1)
    if not isinstance(name, str) or type(hops) is not int or not 1 <= hops <= 4:
        raise ValueError("provide an element and between one and four hops")
    nodes = snapshot["nodes"]
    matches = [name] if name in nodes else [key for key, (title, _) in nodes.items() if title.casefold() == name.casefold()]
    if len(matches) != 1:
        raise ValueError("use the ID or exact, unique element name")
    adjacency = defaultdict(list)
    for source, target, relation in snapshot["edges"]:
        adjacency[source].append((target, source, target, relation))
        adjacency[target].append((source, source, target, relation))
    queue = deque([(matches[0], 0)])
    visited = set(matches)
    seen = set()
    lines = []
    while queue and len(lines) < 24:
        current, depth = queue.popleft()
        if depth == hops:
            continue
        for neighbor, source, target, relation in adjacency[current]:
            edge = source, target, relation
            if edge not in seen:
                seen.add(edge)
                source_name = nodes.get(source, [source])[0]
                target_name = nodes.get(target, [target])[0]
                lines.append(f"{source_name} → {target_name} ({relation})"[:380])
            if neighbor not in visited:
                queue.append((neighbor, depth + 1))
                visited.add(neighbor)
            if len(lines) == 24:
                break
    text = "\n".join(lines) or "No relationships were found."
    if len(lines) == 24:
        text += "\nStopped at 24 relationships."
    return {"key": "graph", "label": "Related elements", "text": text}


def save(path, data):
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as file:
        temporary = Path(file.name)
        file.write(data)
    try:
        temporary.replace(path)
    finally:
        temporary.unlink(missing_ok=True)


class PluginHandler(BaseHTTPRequestHandler):
    def do_POST(self):
        try:
            status, result = self.dispatch()
        except (ValueError, KeyError, TypeError, AttributeError, URLError, ElementTree.ParseError, OSError):
            status, result = 422, {"error": "The resource could not be processed or read."}
        payload = json.dumps(result, ensure_ascii=False).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)

    def dispatch(self):
        if self.path not in ("/figma/process", "/figma/read", "/archimate/process", "/archimate/read"):
            return 404, {}
        length = int(self.headers["Content-Length"])
        if not 0 < length <= 34 * 1024 * 1024:
            return 413, {}
        body = self.rfile.read(length)
        signature = re.fullmatch(r"t=(\d{1,12}),v1=([a-f0-9]{64})", self.headers.get("X-AiHub-Signature", ""))
        if not signature or abs(time.time() - int(signature[1])) > 300:
            return 401, {}
        expected = hmac.new(self.server.signing_key, signature[1].encode() + b"." + body, hashlib.sha256).hexdigest()
        if not hmac.compare_digest(signature[2], expected):
            return 401, {}
        request = json.loads(body)
        _, kind, action = self.path.split("/")
        token = self.headers.get("X-Figma-Token")
        scope = json.dumps([request[key] for key in ("tenant_id", "project_id", "id", "version")] + [kind]).encode()
        cache = self.server.cache / (hashlib.sha256(scope).hexdigest() + ".json")
        if action == "process":
            if not cache.exists():
                upload = base64.b64decode(request["content_base64"], validate=True)
                snapshot = figma_index(upload, token) if kind == "figma" else archimate_index(upload)
                save(cache, json.dumps(snapshot, ensure_ascii=False).encode())
            return 200, json.loads(cache.read_bytes())["index"]
        snapshot = json.loads(cache.read_bytes())
        if kind == "figma":
            return 200, figma_read(snapshot, request["part"], token, cache)
        if request["part"] != "graph":
            return 404, {}
        return 200, archimate_read(snapshot, request["query"])


def main():
    with HTTPServer((os.environ.get("RESOURCE_BIND", "127.0.0.1"), int(os.environ.get("RESOURCE_PORT", "8090"))), PluginHandler) as server:
        server.signing_key = os.environ["RESOURCE_SIGNING_KEY"].encode()
        server.cache = Path(os.environ["RESOURCE_CACHE_DIR"])
        server.cache.mkdir(mode=0o700, parents=True, exist_ok=True)
        server.serve_forever()


if __name__ == "__main__":
    main()
