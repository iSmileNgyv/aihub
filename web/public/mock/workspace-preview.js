(() => {
  let selecting = false;
  const report = (kind, text, filename) => parent.postMessage({ source: "aihub-preview", kind, text, filename }, "*");

  addEventListener("message", ({ source, data }) => {
    if (source !== parent || data?.source !== "aihub-workspace") return;
    if (data.kind === "connect") {
      report("ready");
      report("error", "TypeError: Cannot read properties of undefined (reading 'status')");
    }
    if (data.kind === "select") {
      selecting = data.enabled === true;
      document.body.style.cursor = selecting ? "crosshair" : "";
    }
  });

  addEventListener("error", ({ message, filename, lineno, colno }) => report("error", message, filename && `${filename}:${lineno}:${colno}`));
  addEventListener("unhandledrejection", ({ reason }) => report("error", String(reason)));
  addEventListener("click", (event) => {
    if (!selecting || !(event.target instanceof Element)) return;
    event.preventDefault();
    event.stopImmediatePropagation();
    const element = event.target;
    report("element", [element.tagName.toLowerCase(), element.id && `#${element.id}`, element.textContent?.trim().slice(0, 300)].filter(Boolean).join(" "));
    selecting = false;
    document.body.style.cursor = "";
  }, true);
})();
