using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Quixote.App;

public sealed partial class MainPage : Page
{
  private bool _started;

  public MainPage()
  {
    InitializeComponent();
  }

  private async void OnLoaded(object sender, RoutedEventArgs args)
  {
    if (_started)
    {
      return;
    }

    _started = true;
    var app = Application.Current as App;
    var url = app?.LocalHost?.WebUiUrl;
    if (url is null)
    {
      ShowError("Quixote could not start", app?.HostStartupError ?? "The local UI host did not start.");
      return;
    }

    try
    {
      await WebUi.EnsureCoreWebView2Async();
      var origin = new Uri(url).GetLeftPart(UriPartial.Authority) + "/";
      WebUi.CoreWebView2.NewWindowRequested += (_, e) =>
      {
        e.Handled = true;
        OpenExternal(e.Uri);
      };
      WebUi.CoreWebView2.NavigationStarting += (_, e) =>
      {
        if (!e.Uri.StartsWith(origin, StringComparison.OrdinalIgnoreCase))
        {
          e.Cancel = true;
          OpenExternal(e.Uri);
        }
      };
      WebUi.CoreWebView2.Navigate(url);
    }
    catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
    {
      ShowError("The web view could not start", error.Message);
    }
  }

  private static void OpenExternal(string uri)
  {
    if (Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.Scheme is "http" or "https")
    {
      try
      {
        Process.Start(new ProcessStartInfo(parsed.AbsoluteUri) { UseShellExecute = true })?.Dispose();
      }
      catch (System.ComponentModel.Win32Exception)
      {
      }
    }
  }

  private void ShowError(string title, string message)
  {
    StartupBar.Title = title;
    StartupBar.Message = message;
    StartupBar.IsOpen = true;
  }
}
