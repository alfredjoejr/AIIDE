(function () {
  const container = document.getElementById("terminal-container");
  const sessions = new Map();
  let activeSessionId = null;
  let resizeTimer = null;

  const theme = {
    background: "#181818",
    foreground: "#CCCCCC",
    cursor: "#AEAFAD",
    cursorAccent: "#181818",
    selectionBackground: "#264F78",
    selectionInactiveBackground: "#3A3D41",
    black: "#000000",
    red: "#CD3131",
    green: "#0DBC79",
    yellow: "#E5E510",
    blue: "#2472C8",
    magenta: "#BC3FBC",
    cyan: "#11A8CD",
    white: "#E5E5E5",
    brightBlack: "#666666",
    brightRed: "#F14C4C",
    brightGreen: "#23D18B",
    brightYellow: "#F5F543",
    brightBlue: "#3B8EEA",
    brightMagenta: "#D670D6",
    brightCyan: "#29B8DB",
    brightWhite: "#FFFFFF"
  };

  function postMessage(msg) {
    window.chrome.webview.postMessage(msg);
  }

  function postResize(id, term) {
    if (term.cols > 0 && term.rows > 0) {
      postMessage({ type: "resize", id: id, cols: term.cols, rows: term.rows });
    }
  }

  function fitActive() {
    if (!activeSessionId) {
      return;
    }
    const entry = sessions.get(activeSessionId);
    if (!entry) {
      return;
    }
    try {
      entry.fitAddon.fit();
      postResize(activeSessionId, entry.term);
    } catch (_) {
      // Ignore fit measurements while container is collapsed.
    }
  }

  function scheduleFit() {
    if (resizeTimer) {
      clearTimeout(resizeTimer);
    }
    resizeTimer = setTimeout(function () {
      resizeTimer = null;
      requestAnimationFrame(fitActive);
    }, 30);
  }

  function createSession(id) {
    if (sessions.has(id)) {
      activateSession(id);
      return;
    }

    const pane = document.createElement("div");
    pane.className = "term-pane";
    container.appendChild(pane);

    const term = new window.Terminal({
      theme: theme,
      fontFamily: "Cascadia Code, Consolas, 'Courier New', monospace",
      fontSize: 13,
      lineHeight: 1.2,
      cursorBlink: true,
      scrollback: 5000,
      allowProposedApi: true
    });
    const fitAddon = new window.FitAddon.FitAddon();
    term.loadAddon(fitAddon);
    term.open(pane);

    term.onData(function (data) {
      postMessage({ type: "input", id: id, data: data });
    });

    term.attachCustomKeyEventHandler(function (ev) {
      const key = (ev.key || "").toLowerCase();

      // Shell / IDE shortcuts forwarded out of WebView2
      if (ev.ctrlKey && !ev.altKey && !ev.shiftKey && ev.code === "Backquote") {
        if (ev.type === "keydown") {
          ev.preventDefault();
          postMessage({ type: "shortcut", id: "terminal.toggle" });
        }
        return false;
      }
      if (ev.ctrlKey && !ev.altKey && ev.shiftKey && ev.code === "Backquote") {
        if (ev.type === "keydown") {
          ev.preventDefault();
          postMessage({ type: "shortcut", id: "terminal.new" });
        }
        return false;
      }
      if (ev.ctrlKey && !ev.altKey && !ev.shiftKey && key === "j") {
        if (ev.type === "keydown") {
          ev.preventDefault();
          postMessage({ type: "shortcut", id: "view.togglePanel" });
        }
        return false;
      }
      if (ev.ctrlKey && !ev.altKey && !ev.shiftKey && key === "b") {
        if (ev.type === "keydown") {
          ev.preventDefault();
          postMessage({ type: "shortcut", id: "view.toggleSidebar" });
        }
        return false;
      }
      if (ev.ctrlKey && ev.altKey && !ev.shiftKey && key === "b") {
        if (ev.type === "keydown") {
          ev.preventDefault();
          postMessage({ type: "shortcut", id: "view.toggleAgent" });
        }
        return false;
      }

      // Ctrl+C copies when text is selected; otherwise passes SIGINT (\x03) to ConPTY
      if (ev.ctrlKey && !ev.altKey && !ev.shiftKey && key === "c") {
        if (term.hasSelection()) {
          if (ev.type === "keydown") {
            ev.preventDefault();
            const text = term.getSelection();
            if (text && navigator.clipboard) {
              navigator.clipboard.writeText(text).catch(function () {});
            }
            term.clearSelection();
          }
          return false;
        }
        return true;
      }

      // Ctrl+V pastes clipboard text once without double-firing native paste
      if (ev.ctrlKey && !ev.altKey && !ev.shiftKey && key === "v") {
        if (ev.type === "keydown") {
          ev.preventDefault();
          if (navigator.clipboard) {
            navigator.clipboard.readText().then(function (text) {
              if (text) {
                term.paste(text);
              }
            }).catch(function () {});
          }
        }
        return false;
      }

      return true;
    });

    pane.addEventListener("contextmenu", function (ev) {
      ev.preventDefault();
      if (term.hasSelection()) {
        const selected = term.getSelection();
        if (selected && navigator.clipboard) {
          navigator.clipboard.writeText(selected).catch(function () {});
        }
        term.clearSelection();
      } else if (navigator.clipboard) {
        navigator.clipboard.readText().then(function (text) {
          if (text) {
            term.paste(text);
          }
        }).catch(function () {});
      }
      term.focus();
    });

    sessions.set(id, { pane: pane, term: term, fitAddon: fitAddon });
    activateSession(id);
  }

  function activateSession(id) {
    activeSessionId = id;
    for (const [sid, entry] of sessions.entries()) {
      if (sid === id) {
        entry.pane.classList.add("active");
      } else {
        entry.pane.classList.remove("active");
      }
    }
    const target = sessions.get(id);
    if (target) {
      requestAnimationFrame(function () {
        fitActive();
        target.term.focus();
      });
    }
  }

  function writeOutput(id, data) {
    const entry = sessions.get(id);
    if (entry && data) {
      entry.term.write(data);
    }
  }

  function clearSession(id) {
    const entry = sessions.get(id);
    if (entry) {
      entry.term.clear();
    }
  }

  function focusSession(id) {
    const targetId = id || activeSessionId;
    const entry = targetId ? sessions.get(targetId) : null;
    if (entry) {
      entry.term.focus();
    }
  }

  function disposeSession(id) {
    const entry = sessions.get(id);
    if (!entry) {
      return;
    }
    entry.term.dispose();
    entry.pane.remove();
    sessions.delete(id);
    if (activeSessionId === id) {
      activeSessionId = null;
    }
  }

  const observer = new ResizeObserver(function () {
    scheduleFit();
  });
  observer.observe(container);

  window.chrome.webview.addEventListener("message", function (event) {
    const data = event.data;
    if (!data) {
      return;
    }
    switch (data.type) {
      case "create":
        createSession(data.id);
        break;
      case "activate":
        activateSession(data.id);
        break;
      case "output":
        writeOutput(data.id, data.data);
        break;
      case "clear":
        clearSession(data.id);
        break;
      case "focus":
        focusSession(data.id);
        break;
      case "dispose":
        disposeSession(data.id);
        break;
    }
  });

  postMessage({ type: "ready" });
})();
