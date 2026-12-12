require.config({ paths: { vs: "./vs" } });

require(["vs/editor/editor.main"], function () {
  const editor = monaco.editor.create(document.getElementById("editor"), {
    value: "Open a folder to start editing.",
    language: "plaintext",
    theme: "vs-dark",
    automaticLayout: true,
    fontSize: 14,
    minimap: { enabled: true },
    scrollBeyondLastLine: false
  });
  const models = new Map();
  let activePath = null;
  let suppressModelEvents = false;

  function openFile(message) {
    let model = models.get(message.path);
    if (!model) {
      model = monaco.editor.createModel(message.content, message.language || "plaintext");
      model.onDidChangeContent(function () {
        if (activePath === message.path && !suppressModelEvents) {
          window.chrome.webview.postMessage({ type: "changed", path: message.path });
        }
      });
      models.set(message.path, model);
    }
    activePath = message.path;
    editor.setModel(model);
    editor.focus();
  }

  function replaceFile(message) {
    const model = models.get(message.path);
    if (!model) {
      openFile(message);
      return;
    }

    suppressModelEvents = true;
    model.setValue(message.content);
    suppressModelEvents = false;
  }

  window.aiideSave = function () {
    const model = editor.getModel();
    if (!model || !activePath) {
      return;
    }
    window.chrome.webview.postMessage({
      type: "save",
      path: activePath,
      content: model.getValue()
    });
  };

  editor.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyCode.KeyS, window.aiideSave);
  window.chrome.webview.addEventListener("message", function (event) {
    if (event.data) {
      if (event.data.type === "open") {
        openFile(event.data);
      } else if (event.data.type === "replace") {
        replaceFile(event.data);
      }
    }
  });
  window.chrome.webview.postMessage({ type: "ready" });
});
