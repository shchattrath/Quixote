using Quixote.Engine;
using Quixote.Host;

namespace Quixote.Tests;

public sealed class QxWinPolicyTests
{
  private static bool Approved(string command, string? workspace = null) =>
    QxWinPermissionPolicy.TryAutoApprove(
      new PermissionRequest("r", "t", "Run", command, [new PermissionOption("allow_once", "Allow once", "allow_once")]),
      workspace) is not null;

  [Fact]
  public void QuotedPunctuationAndLongContentAreApproved()
  {
    if (OperatingSystem.IsWindows()) return;
    Assert.True(Approved("qx win html --id a --title 'Q&A: 2 > 1! | $5; (ok)'"));
    Assert.True(Approved("qx win data a --json '{\"html\":\"<b>hi</b>\\nthere\"}'"));
    Assert.True(Approved("qx win data a --json \"{\\\"n\\\":\\\"" + new string('x', 5000) + "\\\"}\""));
    Assert.True(Approved("qx win data a --json '{\n  \"a\": 1\n}'"));
  }

  [Fact]
  public void QuotedHeredocAndJoinedOutputAreApproved()
  {
    if (OperatingSystem.IsWindows()) return;
    Assert.True(Approved("qx win list 2>&1"));
    Assert.True(Approved("qx win html --id a <<'EOF'\n<script>a && b; $x</script>\nEOF"));
    Assert.True(Approved("qx win data a <<'JSON'\n{\"a\": 1}\nJSON\n"));
  }

  [Theory]
  [InlineData("qx win html \"--fi\\\nle\" /etc/passwd")]
  [InlineData("qx win html --id a --title 'x\r\nX: y' --stdin")]
  [InlineData("qx win html <<EOF\n$(id)\nEOF")]
  [InlineData("qx win html <<'EOF'\nx\nEOF\nid")]
  [InlineData("qx win html <<'EOF'\nx\nEOF\nid\nEOF")]
  [InlineData("qx win html <<'EOF' | sh\nx\nEOF")]
  [InlineData("qx win html ' <<'EOF'\nx'; id\nEOF")]
  [InlineData("qx win html --file /etc/passwd <<'EOF'\nx\nEOF")]
  [InlineData("qx win list > /tmp/x 2>&1")]
  [InlineData("qx win list; id; qx win get a…")]
  [InlineData("qx win list > /tmp/x")]
  [InlineData("qx win list\nid")]
  [InlineData("qx win data a --json \"$HOME\"")]
  [InlineData("qx win data a --json \"`id`\"")]
  [InlineData("qx win data a --json \"\\\\$(id)\"")]
  [InlineData("qx win data a --json $SECRET")]
  [InlineData("qx win get 'a\n'")]
  [InlineData("qx win data a --json 'open")]
  [InlineData("qxx win list")]
  public void ShellTricksStillAsk(string command) => Assert.False(Approved(command));

  [Fact]
  public void FilesAreApprovedOnlyInsideTheWorkspaceOrTemp()
  {
    if (OperatingSystem.IsWindows()) return;
    // Outside temp, so only the workspace rule can allow it.
    var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "qx-" + Guid.NewGuid().ToString("N"))).FullName;
    var temp = Path.Combine(Path.GetTempPath(), "qx-" + Guid.NewGuid().ToString("N") + ".html");
    try
    {
      var work = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
      File.WriteAllText(Path.Combine(work, "app.html"), "<p>");
      File.WriteAllText(Path.Combine(root, "secret"), "s");
      File.WriteAllText(temp, "<p>");
      File.CreateSymbolicLink(Path.Combine(work, "link"), Path.Combine(root, "secret"));
      Directory.CreateSymbolicLink(Path.Combine(work, "up"), root);
      File.CreateSymbolicLink(temp + ".link", Path.Combine(root, "secret"));

      Assert.True(Approved("qx win html --id a --file app.html", work));
      Assert.True(Approved($"qx win data a --file '{work}/app.html'", work));
      Assert.True(Approved($"qx win html --file {temp}", work));
      Assert.True(Approved($"qx win html --file {temp}"));
      foreach (var path in new[] { "../secret", "link", "up/secret", $"{root}/secret", temp + ".link", "/etc/passwd", "missing", "-", "~/x" })
      {
        Assert.False(Approved($"qx win html --file {path}", work), path);
      }

      Assert.False(Approved("qx win template t --id a --file ../secret", work));
      Assert.False(Approved("qx win html --file app.html --file ../secret", work));
      Assert.False(Approved("qx win html --file app.html"));
      var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
      Assert.False(Approved($"qx win html --file '{root}/secret'", home));
      Assert.False(Approved($"qx win html --file '{root}/secret'", "/"));
    }
    finally
    {
      Directory.Delete(root, recursive: true);
      File.Delete(temp);
      File.Delete(temp + ".link");
    }
  }
}
