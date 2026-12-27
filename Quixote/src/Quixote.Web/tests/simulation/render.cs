#:property PublishAot=false
#:project ../../../Quixote.Host/Quixote.Host.csproj
using System.Text.Json;
using Quixote.Host;

var html = File.ReadAllText(args[0]);
var window = new ChatWindow("chat-test", "html", "Chat", "ready",
    JsonSerializer.SerializeToElement(new { html }), 1, DateTimeOffset.UnixEpoch);
Console.WriteLine(JsonSerializer.Serialize(new {
    body = HtmlWindowFrameRenderer.Render(window),
    policy = HtmlWindowFrameRenderer.ContentSecurityPolicy
}));
