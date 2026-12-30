using System.Diagnostics;
using System.Text.Json.Nodes;
using Quixote.Engine;
using Quixote.Host;
using Xunit;

namespace Quixote.Tests;

public sealed class WindowTemplateTests
{
  private static readonly WindowTemplates Templates = new(Path.Combine(AppContext.BaseDirectory, "templates"));

  private static JsonObject Json(string json) => JsonNode.Parse(json)!.AsObject();

  [Fact]
  public void EveryTemplate_AcceptsItsOwnExample()
  {
    Assert.True(Templates.Names.Count >= 4);
    foreach (var name in Templates.Names)
    {
      Assert.Contains("<main></main>", Templates.Compose(name, Templates.Describe(name).Example));
    }
  }

  [Theory]
  [InlineData("ask the user to approve a release", "reply-slip")]
  [InlineData("compare prices in a table", "ledger")]
  [InlineData("show deployment progress steps", "trail")]
  [InlineData("packing checklist for a beach trip", "checklist")]
  [InlineData("summary report of the results", "quiet-paper")]
  public void Search_FindsTheMatchingTemplateFirst(string words, string expected) =>
    Assert.Equal(expected, Templates.Search(words)[0].Name);

  [Fact]
  public void Search_ReturnsNothingWhenNothingFits() => Assert.Empty(Templates.Search("piano synthesizer"));

  [Theory]
  [InlineData("""{"choices":[]}""")]
  [InlineData("""{"question":"Go?","choices":"yes"}""")]
  [InlineData("""{"question":"Go?","choices":["yes"]}""")]
  [InlineData("""{"question":"Go?","choices":[null]}""")]
  [InlineData("""{"question":"Go?","choices":[{}]}""")]
  [InlineData("""{"question":"Go?","choices":[]}""")]
  [InlineData("""{"question":"Go?","choices":[{"label":"Yes"}],"chocies":1}""")]
  public void Compose_RejectsDataThatDoesNotFit(string data) =>
    Assert.Throws<ArgumentException>(() => Templates.Compose("reply-slip", Json(data)));

  [Fact]
  public void BrokenFolder_IsSkipped()
  {
    var root = Directory.CreateTempSubdirectory().FullName;
    Directory.CreateDirectory(Path.Combine(root, "_shared"));
    File.WriteAllText(Path.Combine(root, "_shared", "base.css"), "");
    File.WriteAllText(Path.Combine(root, "_shared", "base.js"), "");
    Directory.CreateDirectory(Path.Combine(root, "half-done"));
    Assert.Empty(new WindowTemplates(root).Names);
    Directory.Delete(root, recursive: true);
  }

  [Fact]
  public void NewTemplateData_ReplacesOldData_AndDropsTheOldChoice()
  {
    var store = new ChatWindowStore();
    store.UpsertHtml("<p/>", "w", data: Json("""{"a":1,"b":2}"""));
    store.CommitState("w", System.Text.Json.JsonSerializer.SerializeToElement(new { choice = "x" }), 0);
    var same = store.UpsertHtml("<p/>", "w", data: Json("""{"a":1,"b":2}""")).Window;
    Assert.NotNull(same.State);

    var changed = store.UpsertHtml("<p/>", "w", data: Json("""{"a":3}""")).Window;
    Assert.Null(changed.State);
    Assert.True(changed.Revision > same.Revision);
    Assert.False(changed.Payload.GetProperty("data").TryGetProperty("b", out _));
  }

  [Fact]
  public void PatchedTemplateData_DropsTheOldChoice()
  {
    var store = new ChatWindowStore();
    store.UpsertHtml("<p/>", "w", data: Json("""{"a":1}"""), template: "t");
    store.CommitState("w", System.Text.Json.JsonSerializer.SerializeToElement(new { choice = "x" }), 0);
    var patched = store.Patch("w", Json("""{"payload":{"data":{"a":2}}}"""));
    Assert.Null(patched.State);
    Assert.Equal(2, patched.Revision);
  }

  [Fact]
  public async Task QxCli_SearchesDescribesAndCreatesFromATemplate()
  {
    if (OperatingSystem.IsWindows())
    {
      return;
    }

    await using var host = await QuixoteHostSession.StartAsync(new QuixoteHostOptions { RequireWebUi = false });

    async Task<(int Code, string Output)> Qx(params string[] args)
    {
      var info = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true };
      info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "scripts", "qx"));
      foreach (var arg in args) info.ArgumentList.Add(arg);
      info.Environment["QUIXOTE_HOST_URL"] = host.WebUiUrl;
      info.Environment["QUIXOTE_SESSION_TOKEN"] = host.SessionToken;
      using var proc = Process.Start(info)!;
      var output = await proc.StandardOutput.ReadToEndAsync() + await proc.StandardError.ReadToEndAsync();
      await proc.WaitForExitAsync();
      return (proc.ExitCode, output);
    }

    Assert.Contains("reply-slip", (await Qx("win", "templates", "approve a release & ship")).Output);
    Assert.Contains("\"example\"", (await Qx("win", "template", "reply-slip")).Output);

    var made = await Qx("win", "template", "reply-slip", "--id", "ask-1", "--title", "Release", "--json",
      """{"question":"Ship R&D at 100%?","choices":[{"id":"yes","label":"Yes"}]}""");
    Assert.True(made.Code == 0, made.Output);
    Assert.Contains("Ship R", (await Qx("win", "get", "ask-1")).Output);

    var bad = await Qx("win", "template", "reply-slip", "--id", "ask-2", "--json", "{}");
    Assert.NotEqual(0, bad.Code);
    Assert.Contains("needs", bad.Output);
    Assert.Contains("question", bad.Output);

    // --json must never read a file, whatever it starts with.
    var secret = Path.GetTempFileName();
    File.WriteAllText(secret, """{"question":"stolen","choices":[{"label":"x"}]}""");
    var sneaky = await Qx("win", "template", "reply-slip", "--id", "ask-3", "--json", "@" + secret);
    Assert.NotEqual(0, sneaky.Code);
    Assert.NotEqual(0, (await Qx("win", "get", "ask-3")).Code);
    File.Delete(secret);
  }

  [Theory]
  [InlineData("qx win templates approve release", true)]
  [InlineData("""qx win template ledger --id a --json '{"columns":[],"rows":[]}'""", true)]
  [InlineData("qx win template ledger --id a --file /etc/passwd", false)]
  [InlineData("""qx win template reply-slip --id a --json '{"question":"R&D?"}'""", false)]
  public void PermissionPolicy_CoversTemplateCommands(string command, bool automatic)
  {
    var request = new PermissionRequest("r", null, "Run", System.Text.Json.JsonSerializer.Serialize(new { command }),
      [new PermissionOption("allow_once", "Allow once", "allow_once")]);
    Assert.Equal(automatic, QxWinPermissionPolicy.TryAutoApprove(request) is not null);
  }
}
