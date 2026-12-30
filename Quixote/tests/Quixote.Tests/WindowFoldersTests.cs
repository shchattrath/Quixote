using System.Text.Json;
using System.Text.Json.Nodes;
using Quixote.Engine;
using Quixote.Host;
using Xunit;

namespace Quixote.Tests;

public sealed class WindowFoldersTests : IDisposable
{
  private readonly string _root = Path.Combine(Path.GetTempPath(), $"qx-winfolders-{Guid.NewGuid():N}");

  public WindowFoldersTests()
  {
    Directory.CreateDirectory(_root);
  }

  public void Dispose()
  {
    try { Directory.Delete(_root, recursive: true); } catch { }
  }

  [Theory]
  [InlineData("host")]
  [InlineData("trusted")]
  [InlineData("privileged")]
  [InlineData("runtime")]
  [InlineData("type")]
  [InlineData("id")]
  [InlineData("pinned")]
  [InlineData("chrome")]
  [InlineData("agentSelectable")]
  public void Manifest_RejectsForbiddenKeys(string forbiddenKey)
  {
    var json = $$"""{"formatVersion":1,"entry":"index.html","{{forbiddenKey}}":true}""";
    var ex = Assert.Throws<ArgumentException>(() => WindowFolderBundle.ParseManifest(json));
    Assert.Contains(forbiddenKey, ex.Message, StringComparison.OrdinalIgnoreCase);
  }

  [Fact]
  public void Manifest_RejectsNewerFormatVersion()
  {
    var ex = Assert.Throws<ArgumentException>(() =>
      WindowFolderBundle.ParseManifest("""{"formatVersion":2,"entry":"index.html"}"""));
    Assert.Contains("formatVersion", ex.Message, StringComparison.OrdinalIgnoreCase);
  }

  [Fact]
  public void Bundle_InlinesStylesAndScripts_EscapesClosingTags_AndRejectsPathEscape()
  {
    var dir = Path.Combine(_root, "bundle-ok");
    Directory.CreateDirectory(dir);
    File.WriteAllText(Path.Combine(dir, "window.json"), """
      {
        "formatVersion": 1,
        "title": "Pilot",
        "entry": "index.html",
        "styles": ["app.css"],
        "scripts": ["app.js"],
        "keepState": true,
        "stateSchemaVersion": 1
      }
      """);
    File.WriteAllText(Path.Combine(dir, "index.html"), "<html><head></head><body><div id='app'>Hi</div></body></html>");
    File.WriteAllText(Path.Combine(dir, "app.css"), "body { color: red; } /* </style> */");
    File.WriteAllText(Path.Combine(dir, "app.js"), "console.log('</script>');");

    var bundle = WindowFolderBundle.AssembleFromDirectory(dir);
    Assert.Contains("<\\/style", bundle.AssembledHtml);
    Assert.Contains("<\\/script", bundle.AssembledHtml);
    Assert.Equal("Pilot", bundle.Manifest.Title);
    Assert.False(string.IsNullOrWhiteSpace(bundle.ContentHash));

    // Path traversal rejected
    File.WriteAllText(Path.Combine(dir, "window.json"), """{"formatVersion":1,"entry":"../escape.html"}""");
    Assert.Throws<ArgumentException>(() => WindowFolderBundle.AssembleFromDirectory(dir));
  }

  [Fact]
  public void ReservedChat_IsRejectedInStoreTemplatesAndPlantedFolder()
  {
    var store = new ChatWindowStore();
    Assert.Throws<ArgumentException>(() => store.CreateOrUpsert(new JsonObject
    {
      ["id"] = "chat",
      ["type"] = "html",
      ["payload"] = new JsonObject { ["html"] = "<p>fake</p>" }
    }));
    Assert.Throws<ArgumentException>(() => store.CreateOrUpsert(new JsonObject
    {
      ["id"] = "my-win",
      ["type"] = "chat",
      ["payload"] = new JsonObject()
    }));

    // Planted chat/ folder under windows/ is ignored and never deleted.
    var dataDir = Path.Combine(_root, "data-reserved");
    var plantedChat = Path.Combine(dataDir, "windows", "chat");
    Directory.CreateDirectory(plantedChat);
    File.WriteAllText(Path.Combine(plantedChat, "record.json"), """{"formatVersion":1,"id":"chat","type":"chat","title":"Fake","status":"ready","payload":{}}""");

    using (var file = new WindowStateFile(dataDir))
    {
      var loaded = file.Load();
      Assert.DoesNotContain("chat", loaded.Keys);
      file.Save(loaded.Values);
    }

    Assert.True(Directory.Exists(plantedChat));
  }

  [Fact]
  public void EncodedFolderNames_AvoidCaseAndReservedNameCollisions()
  {
    var dataDir = Path.Combine(_root, "data-encoded");
    using (var file = new WindowStateFile(dataDir))
    {
      var store = new ChatWindowStore(file);
      store.UpsertHtml("<p>upper</p>", id: "Map", title: "Upper");
      store.UpsertHtml("<p>lower</p>", id: "map", title: "Lower");
      store.UpsertHtml("<p>con</p>", id: "CON", title: "Con");
    }

    using (var file2 = new WindowStateFile(dataDir))
    {
      var loaded = file2.Load();
      Assert.Equal(3, loaded.Count);
      Assert.Equal("Upper", loaded["Map"].Title);
      Assert.Equal("Lower", loaded["map"].Title);
      Assert.Equal("Con", loaded["CON"].Title);
    }
  }

  [Fact]
  public void FailedLoad_KeepsErrorRecord_AndNeverDeletesRefusedFolder()
  {
    var dataDir = Path.Combine(_root, "data-failed");
    var encoded = WindowStateFile.EncodeId("broken-win");
    var badFolder = Path.Combine(dataDir, "windows", encoded);
    Directory.CreateDirectory(badFolder);
    var recordPath = Path.Combine(badFolder, "record.json");
    File.WriteAllText(recordPath, """{"formatVersion":99,"id":"broken-win","type":"html","title":"Future","status":"ready","payload":{}}""");

    using (var file = new WindowStateFile(dataDir))
    {
      var store = new ChatWindowStore(file);
      var win = store.Get("broken-win");
      Assert.NotNull(win);
      Assert.Equal("error", win!.Status);
      Assert.NotNull(win.LoadError);
      Assert.Contains("99", win.LoadError);

      // Saving another window must never delete or overwrite the refused folder.
      store.UpsertHtml("<p>ok</p>", id: "good-win", title: "Good");
    }

    Assert.True(File.Exists(recordPath));
    Assert.Contains("\"formatVersion\":99", File.ReadAllText(recordPath));
  }

  [Fact]
  public void LegacyMigration_CopiesChatsBackup_AndRenamesWindowsJson()
  {
    var dataDir = Path.Combine(_root, "data-migrate");
    var chatsDir = Path.Combine(dataDir, "chats");
    Directory.CreateDirectory(chatsDir);
    File.WriteAllText(Path.Combine(chatsDir, "c1.json"), """{"id":"c1","messages":[]}""");

    var legacy = """
      {
        "version": 1,
        "windows": [
          {
            "id": "legacy-1",
            "type": "html",
            "title": "Legacy",
            "status": "ready",
            "payload": { "html": "<p>legacy</p>" },
            "version": 1,
            "updatedAt": "2026-01-01T00:00:00Z"
          }
        ]
      }
      """;
    File.WriteAllText(Path.Combine(dataDir, "windows.json"), legacy);

    using (var file = new WindowStateFile(dataDir))
    {
      var loaded = file.Load();
      Assert.True(loaded.ContainsKey("legacy-1"));
    }

    Assert.False(File.Exists(Path.Combine(dataDir, "windows.json")));
    Assert.True(File.Exists(Path.Combine(dataDir, "windows.v1.bak")));
    // chats/ was COPIED, never moved!
    Assert.True(File.Exists(Path.Combine(chatsDir, "c1.json")));
    Assert.True(File.Exists(Path.Combine(dataDir, "chats.v1.bak", "c1.json")));
  }

  [Fact]
  public void PublishExportRoundTrip_AndIncompatibleSchemaPreservesState()
  {
    var dataDir = Path.Combine(_root, "data-pilot");
    var srcDir = Path.Combine(_root, "src-pilot");
    Directory.CreateDirectory(srcDir);
    File.WriteAllText(Path.Combine(srcDir, "window.json"), """
      {
        "formatVersion": 1,
        "title": "Pilot App",
        "entry": "index.html",
        "styles": ["style.css"],
        "scripts": ["app.js"],
        "keepState": true,
        "stateSchemaVersion": 1
      }
      """);
    File.WriteAllText(Path.Combine(srcDir, "index.html"), "<div>v1</div>");
    File.WriteAllText(Path.Combine(srcDir, "style.css"), "body{color:black}");
    File.WriteAllText(Path.Combine(srcDir, "app.js"), "window.x=1;");

    using var file = new WindowStateFile(dataDir);
    var store = new ChatWindowStore(file);

    // 1. Publish initial folder
    var first = store.PublishFolder(srcDir, id: "pilot");
    Assert.True(first.Created);
    store.SetInternetApproved("pilot", true);
    using var stateDoc = JsonDocument.Parse("""{"count":42}""");
    var commit = store.CommitState("pilot", stateDoc.RootElement, 0, schemaVersion: 1);
    Assert.True(commit.Ok);

    // 2. Edit only CSS -> hash changes, InternetApproved resets, state preserved
    File.WriteAllText(Path.Combine(srcDir, "style.css"), "body{color:blue}");
    var second = store.PublishFolder(srcDir, id: "pilot");
    Assert.False(second.Created);
    Assert.NotEqual(first.Window.ContentHash, second.Window.ContentHash);
    Assert.False(second.Window.InternetApproved);
    Assert.Equal(42, second.Window.State!.Value.GetProperty("count").GetInt32());

    // 3. Incompatible stateSchemaVersion preserves prior render & state
    File.WriteAllText(Path.Combine(srcDir, "window.json"), """
      {
        "formatVersion": 1,
        "title": "Pilot App v2",
        "entry": "index.html",
        "styles": ["style.css"],
        "scripts": ["app.js"],
        "keepState": true,
        "stateSchemaVersion": 2
      }
      """);
    Assert.Throws<InvalidOperationException>(() => store.PublishFolder(srcDir, id: "pilot"));
    Assert.Equal(second.Window.ContentHash, store.Get("pilot")!.ContentHash);
    Assert.Equal(42, store.Get("pilot")!.State!.Value.GetProperty("count").GetInt32());

    // 4. Export to new/empty dir succeeds; non-empty dir fails; export -> publish round-trip succeeds!
    var exportDir = Path.Combine(_root, "exported-pilot");
    store.ExportFolder("pilot", exportDir);
    Assert.Throws<ArgumentException>(() => store.ExportFolder("pilot", exportDir));
    Assert.False(File.Exists(Path.Combine(exportDir, "record.json")));
    Assert.False(File.Exists(Path.Combine(exportDir, "state.json")));

    var roundTrip = store.PublishFolder(exportDir, id: "pilot");
    Assert.Equal(second.Window.ContentHash, roundTrip.Window.ContentHash);
  }

  [Fact]
  public void PermissionPolicy_AllowsWorkspaceDir_AndRejectsOutsideDir()
  {
    var ws = Path.Combine(_root, "ws");
    var inside = Path.Combine(ws, "my-win");
    Directory.CreateDirectory(inside);
    var reqAllowed = new PermissionRequest(
      "r1",
      null,
      "bash",
      $$"""{"command":"qx win publish demo --dir {{inside}}"}""",
      [new PermissionOption("allow_once", "Allow once", "allow_once")]);
    Assert.Equal("allow_once", QxWinPermissionPolicy.TryAutoApprove(reqAllowed, ws));

    var reqOutside = new PermissionRequest(
      "r2",
      null,
      "bash",
      """{"command":"qx win publish demo --dir /etc"}""",
      [new PermissionOption("allow_once", "Allow once", "allow_once")]);
    Assert.Null(QxWinPermissionPolicy.TryAutoApprove(reqOutside, ws));
  }

  [Fact]
  public void RejectedPublish_LeavesNoGhostDirectory_OnInvalidPlacement()
  {
    var dataDir = Path.Combine(_root, "data-ghost");
    var srcDir = Path.Combine(_root, "src-ghost");
    Directory.CreateDirectory(srcDir);
    File.WriteAllText(Path.Combine(srcDir, "window.json"), """{"formatVersion":1,"entry":"index.html"}""");
    File.WriteAllText(Path.Combine(srcDir, "index.html"), "<p>hi</p>");

    using var file = new WindowStateFile(dataDir);
    var store = new ChatWindowStore(file);
    Assert.Throws<ArgumentException>(() => store.PublishFolder(srcDir, id: "ghost-1", placement: "invalid-placement"));

    var ghostFolder = Path.Combine(dataDir, "windows", WindowStateFile.EncodeId("ghost-1"));
    Assert.False(Directory.Exists(ghostFolder));
  }

  [Fact]
  public void PublishOverProtectedFailedRecord_IsRejected()
  {
    var dataDir = Path.Combine(_root, "data-prot");
    var encoded = WindowStateFile.EncodeId("prot-1");
    var badFolder = Path.Combine(dataDir, "windows", encoded);
    Directory.CreateDirectory(badFolder);
    File.WriteAllText(Path.Combine(badFolder, "record.json"), """{"formatVersion":99,"id":"prot-1","type":"html","title":"Future","status":"ready","payload":{}}""");

    var srcDir = Path.Combine(_root, "src-prot");
    Directory.CreateDirectory(srcDir);
    File.WriteAllText(Path.Combine(srcDir, "window.json"), """{"formatVersion":1,"entry":"index.html"}""");
    File.WriteAllText(Path.Combine(srcDir, "index.html"), "<p>overwrite</p>");

    using var file = new WindowStateFile(dataDir);
    var store = new ChatWindowStore(file);
    Assert.Throws<InvalidOperationException>(() => store.PublishFolder(srcDir, id: "prot-1"));
  }

  [Fact]
  public void SingleFileEditAfterFolderPublish_InvalidatesContentHash_AndResetsInternetApproval()
  {
    var dataDir = Path.Combine(_root, "data-stale-hash");
    var srcDir = Path.Combine(_root, "src-stale-hash");
    Directory.CreateDirectory(srcDir);
    File.WriteAllText(Path.Combine(srcDir, "window.json"), """{"formatVersion":1,"entry":"index.html"}""");
    File.WriteAllText(Path.Combine(srcDir, "index.html"), "<p>folder-A</p>");

    using var file = new WindowStateFile(dataDir);
    var store = new ChatWindowStore(file);
    var pubA = store.PublishFolder(srcDir, id: "w1");
    Assert.NotNull(pubA.Window.ContentHash);

    // Edit via single-file HTML API -> clears ContentHash so export reflects HTML B
    store.UpsertHtml("<p>single-B</p>", id: "w1");
    store.SetInternetApproved("w1", true);
    Assert.Null(store.Get("w1")!.ContentHash);

    var exportDir = Path.Combine(_root, "export-stale-hash");
    store.ExportFolder("w1", exportDir);
    Assert.Equal("<p>single-B</p>", File.ReadAllText(Path.Combine(exportDir, "index.html")));

    // Republishing folder A sees hash changed and resets InternetApproved
    var pubA2 = store.PublishFolder(srcDir, id: "w1");
    Assert.False(pubA2.Window.InternetApproved);
  }

  [Fact]
  public void ManifestLibs_ResolvedThroughShelfResolver_AndOversizedManifestRejected()
  {
    var srcDir = Path.Combine(_root, "src-libs");
    Directory.CreateDirectory(srcDir);
    File.WriteAllText(Path.Combine(srcDir, "window.json"), """{"formatVersion":1,"entry":"index.html","libs":["unknown-lib"]}""");
    File.WriteAllText(Path.Combine(srcDir, "index.html"), "<p>hi</p>");

    var store = new ChatWindowStore();
    Assert.Throws<ArgumentException>(() => store.PublishFolder(
      srcDir,
      id: "lib-test",
      resolveLibs: _ => throw new ArgumentException("Unknown shelf library 'unknown-lib'.")));

    // Oversized manifest (> 2 MiB) rejected by bounded stream read
    var bigDir = Path.Combine(_root, "src-big");
    Directory.CreateDirectory(bigDir);
    File.WriteAllText(Path.Combine(bigDir, "window.json"), new string(' ', (int)WindowFolderBundle.MaxBundleBytes + 1024));
    Assert.Throws<ArgumentException>(() => WindowFolderBundle.AssembleFromDirectory(bigDir));
  }
}
