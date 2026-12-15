require.config({ paths: { vs: "./vs" } });

require(["vs/editor/editor.main"], function () {
  monaco.editor.defineTheme("aiide-dark", {
    base: "vs-dark",
    inherit: true,
    rules: [],
    colors: {
      "editor.background": "#1F1F1F",
      "editorGutter.background": "#1F1F1F",
      "editor.lineHighlightBackground": "#2A2D2E50",
      "editorLineNumber.foreground": "#6E7681",
      "editorLineNumber.activeForeground": "#CCCCCC"
    }
  });

  const editor = monaco.editor.create(document.getElementById("editor"), {
    value: "",
    language: "plaintext",
    theme: "aiide-dark",
    automaticLayout: true,
    fontFamily: "Cascadia Code, Consolas, monospace",
    fontSize: 14,
    minimap: { enabled: true },
    scrollBeyondLastLine: false,
    renderLineHighlight: "all",
    smoothScrolling: true,
    cursorBlinking: "smooth",
    padding: { top: 6 }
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

  function closeFile(message) {
    const model = models.get(message.path);
    if (model) {
      if (activePath === message.path) {
        activePath = null;
        editor.setModel(null);
      }
      model.dispose();
      models.delete(message.path);
    }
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

  function postShortcut(id) {
    window.chrome.webview.postMessage({ type: "shortcut", id: id });
  }

  editor.onDidChangeCursorSelection(function (e) {
    const position = e.selection.getPosition();
    const model = editor.getModel();
    const selected = model ? model.getValueInRange(e.selection).length : 0;
    window.chrome.webview.postMessage({
      type: "cursor",
      line: position.lineNumber,
      column: position.column,
      selected: selected
    });
  });

  editor.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyCode.KeyS, window.aiideSave);
  editor.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyCode.KeyB, function () { postShortcut("view.toggleSidebar"); });
  editor.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyCode.KeyJ, function () { postShortcut("view.togglePanel"); });
  editor.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyCode.Backquote, function () { postShortcut("terminal.toggle"); });
  editor.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyMod.Shift | monaco.KeyCode.KeyE, function () { postShortcut("view.explorer"); });
  editor.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyMod.Shift | monaco.KeyCode.KeyF, function () { postShortcut("view.search"); });
  editor.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyMod.Shift | monaco.KeyCode.KeyG, function () { postShortcut("view.scm"); });
  editor.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyMod.Shift | monaco.KeyCode.KeyD, function () { postShortcut("view.run"); });
  editor.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyMod.Shift | monaco.KeyCode.KeyX, function () { postShortcut("view.extensions"); });
  editor.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyCode.KeyN, function () { postShortcut("file.newFile"); });
  editor.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyCode.KeyO, function () { postShortcut("file.openFile"); });
  editor.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyCode.KeyW, function () { postShortcut("file.closeEditor"); });
  editor.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyMod.Alt | monaco.KeyCode.KeyB, function () { postShortcut("view.toggleAgent"); });

  window.chrome.webview.addEventListener("message", function (event) {
    const data = event.data;
    if (!data) {
      return;
    }
    if (data.type === "open") {
      openFile(data);
    } else if (data.type === "replace") {
      replaceFile(data);
    } else if (data.type === "close") {
      closeFile(data);
    } else if (data.type === "command") {
      editor.focus();
      editor.trigger("aiide", data.id, null);
    } else if (data.type === "options") {
      editor.updateOptions(data.options);
    }
  });

  window.chrome.webview.postMessage({ type: "ready" });
});
