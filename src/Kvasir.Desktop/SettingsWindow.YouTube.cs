using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using Kvasir.Configuration;
using Kvasir.Desktop.Localization;
using Microsoft.Win32;

namespace Kvasir.Desktop;

public partial class SettingsWindow
{
    private YouTubeAuthMode SelectedYouTubeBrowser =>
        YouTubeBrowserBox.SelectedValue is YouTubeAuthMode.Edge ? YouTubeAuthMode.Edge : YouTubeAuthMode.Chrome;

    internal void ShowYouTubeAuthentication()
    {
        Loaded += (_, _) =>
        {
            YouTubeAuthSection.BringIntoView();
            YouTubeOpenButton.Focus();
        };
    }

    private void LoadYouTubeAuthentication()
    {
        try { SetYouTubeAuthStatus(_botConfiguration.ReadYouTubeAuthentication()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            YouTubeAuthMessage.Text = UiText.Get("YouTubeAuthReadFailed");
        }
    }

    private void OpenYouTubeInBrowser_Click(object sender, RoutedEventArgs e)
    {
        YouTubeAuthMode mode = SelectedYouTubeBrowser;
        string executable = mode == YouTubeAuthMode.Edge ? "msedge.exe" : "chrome.exe";
        try
        {
            using var browser = Process.Start(new ProcessStartInfo(executable, "https://www.youtube.com/")
            {
                UseShellExecute = true,
            });
            YouTubeAuthMessage.Text = UiText.Get("YouTubeSignInInBrowser");
        }
        catch (Win32Exception)
        {
            YouTubeAuthMessage.Text = UiText.Get("YouTubeBrowserOpenFailed");
        }
    }

    private void UseYouTubeBrowser_Click(object sender, RoutedEventArgs e) =>
        SaveYouTubeAuthentication(new(SelectedYouTubeBrowser));

    private void DisableYouTubeAuth_Click(object sender, RoutedEventArgs e) =>
        SaveYouTubeAuthentication(new());

    private void ChooseYouTubeCookies_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = UiText.Get("YouTubeChooseCookies"),
            Filter = UiText.Get("YouTubeCookiesFilter"),
            CheckFileExists = true,
        };
        if (picker.ShowDialog(this) == true)
            SaveYouTubeAuthentication(new(YouTubeAuthMode.CookiesFile, picker.FileName));
    }

    private void SaveYouTubeAuthentication(YouTubeAuthentication authentication)
    {
        try
        {
            _botConfiguration.SaveYouTubeAuthentication(authentication);
            SetYouTubeAuthStatus(authentication);
            YouTubeAuthMessage.Text = "";
        }
        catch (InvalidDataException) { YouTubeAuthMessage.Text = UiText.Get("YouTubeCookiesInvalid"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            YouTubeAuthMessage.Text = UiText.Get("YouTubeAuthSaveFailed");
        }
    }

    private void SetYouTubeAuthStatus(YouTubeAuthentication authentication)
    {
        if (authentication.Mode is YouTubeAuthMode.Chrome or YouTubeAuthMode.Edge)
            YouTubeBrowserBox.SelectedValue = authentication.Mode;

        YouTubeAuthStatus.Text = authentication.Mode switch
        {
            YouTubeAuthMode.Chrome => UiText.Format("YouTubeAuthBrowserSelected", "Google Chrome"),
            YouTubeAuthMode.Edge => UiText.Format("YouTubeAuthBrowserSelected", "Microsoft Edge"),
            YouTubeAuthMode.Firefox => UiText.Format("YouTubeAuthBrowserSelected", "Firefox"),
            YouTubeAuthMode.CookiesFile => UiText.Format("YouTubeAuthFileSelected", Path.GetFileName(authentication.CookiesFile) ?? ""),
            _ => UiText.Get("YouTubeAuthAnonymous"),
        };
    }
}
