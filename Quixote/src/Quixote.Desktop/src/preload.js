const { contextBridge, ipcRenderer } = require("electron");

contextBridge.exposeInMainWorld("quixoteDesktop", {
  chooseFolder: (current) => ipcRenderer.invoke("quixote:choose-folder", current),
});
