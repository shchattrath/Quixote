const path = require("node:path");

module.exports = {
  packagerConfig: {
    name: "Quixote",
    executableName: "Quixote",
    asar: true,
    extraResource: [
      path.resolve(__dirname, "staged-resources", "wwwroot"),
      path.resolve(__dirname, "staged-resources", "runner"),
      path.resolve(__dirname, "staged-resources", "mcp-bridge"),
    ],
    ignore: [
      /^\/staged-resources/,
      /^\/out/,
      /^\/tests/,
      /^\/scripts/,
    ],
  },
  makers: [
    {
      name: "@electron-forge/maker-zip",
      platforms: ["darwin", "win32"],
    },
  ],
};
