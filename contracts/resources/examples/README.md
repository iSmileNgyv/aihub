# Design resource plugin example

Install `manifest.example.json` with the URL of this standalone plugin. Run `python3 resource_plugin.py` with `RESOURCE_SIGNING_KEY` set to the installation's signing secret and `RESOURCE_CACHE_DIR` pointing to a private persistent directory. Bind behind HTTPS, or enable private HTTP solely for development. Use one service identity and cache per installation.

- Figma. Set the plugin's `figma_token` to a credential with `file_content:read`. Upload a UTF-8 JSON file like `{"file_key":"…"}` as type Figma. The plugin indexes frames at that design version, then renders and caches one JPEG per requested frame. Use an empty `query` object for a frame. [Figma file endpoints](https://developers.figma.com/docs/rest-api/file-endpoints/)
- ArchiMate. Upload a UTF-8 Open Exchange XML file as type ArchiMate. Its `graph` part accepts `{"element":"ID or exact name","hops":2}`. Results include up to 24 directed relationships found within at most four hops.
