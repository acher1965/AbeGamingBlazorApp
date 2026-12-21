window.abegamingUi = window.abegamingUi || {};

window.abegamingUi.scrollIntoViewById = function (id) {
  const el = document.getElementById(id);
  if (el) {
    el.scrollIntoView({ behavior: "smooth" });
  }
};

// File handling for the North Africa '41 .vlog repair page.
// Where the File System Access API exists (Chrome, Edge), the chosen file's handle is kept so the
// Save As dialog can open in the same folder; elsewhere the page uses <input type=file> and a download.
window.abegamingVlog = (function () {
  const fileTypes = [{ description: "Vassal log", accept: { "application/octet-stream": [".vlog"] } }];
  let sourceHandle = null;

  function isAbort(error) {
    return error && error.name === "AbortError";
  }

  return {
    canUseFilePickers: function () {
      return typeof window.showOpenFilePicker === "function" && typeof window.showSaveFilePicker === "function";
    },

    // Returns { name, size } of the chosen file, or null if the user cancelled.
    pickFile: async function () {
      let handles;
      try {
        handles = await window.showOpenFilePicker({ types: fileTypes, multiple: false });
      } catch (error) {
        if (isAbort(error)) {
          return null;
        }
        throw error;
      }
      const file = await handles[0].getFile();
      sourceHandle = handles[0];
      return { name: file.name, size: file.size };
    },

    readPickedFile: async function () {
      const file = await sourceHandle.getFile();
      return new Uint8Array(await file.arrayBuffer());
    },

    // Returns { status: "saved" | "cancelled" | "same-file", name }.
    saveWithPicker: async function (suggestedName, bytes) {
      let target;
      try {
        try {
          target = await window.showSaveFilePicker({ suggestedName: suggestedName, startIn: sourceHandle || undefined, types: fileTypes });
        } catch (error) {
          // Older Chromium versions reject a file handle as startIn; retry without it.
          if (!(error instanceof TypeError)) {
            throw error;
          }
          target = await window.showSaveFilePicker({ suggestedName: suggestedName, types: fileTypes });
        }
      } catch (error) {
        if (isAbort(error)) {
          return { status: "cancelled", name: null };
        }
        throw error;
      }

      if (sourceHandle && await target.isSameEntry(sourceHandle)) {
        return { status: "same-file", name: target.name };
      }

      const writable = await target.createWritable();
      await writable.write(bytes);
      await writable.close();
      return { status: "saved", name: target.name };
    },

    download: function (fileName, bytes) {
      const url = URL.createObjectURL(new Blob([bytes], { type: "application/octet-stream" }));
      const link = document.createElement("a");
      link.href = url;
      link.download = fileName;
      document.body.appendChild(link);
      link.click();
      link.remove();
      setTimeout(function () { URL.revokeObjectURL(url); }, 10000);
    }
  };
})();
