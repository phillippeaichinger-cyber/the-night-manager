using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Diagnostics;
using System.Windows;

namespace NightManager.Plugin.Options {
    /// <summary>The owner's support ID (to post with a problem report) and "a newer plugin is out" (docs/VERSIONS.md).</summary>
    public sealed partial class OptionsViewModel {
        /// <summary>"NM-7K3-QX9"; null until paired and the server has said.</summary>
        [ObservableProperty]
        private string supportIdText;

        [ObservableProperty]
        private string supportIdMessage;

        /// <summary>"Version 2.1.8 is out"; null while this plugin is the newest.</summary>
        [ObservableProperty]
        private string updateText;

        [ObservableProperty]
        private string updateNotes;

        [ObservableProperty]
        private string updateUrl;

        private void RefreshUpdates() {
            SupportIdText = service.SupportIdText;
            var newer = service.NewerPlugin;
            UpdateText = newer is null ? null : $"Version {newer.Version} is out";
            UpdateNotes = newer?.Notes;
            UpdateUrl = newer?.Url is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) ? url : null;
        }

        [RelayCommand]
        private void CopySupportId() {
            if (service.SupportId is { Length: > 0 } id) {
                Clipboard.SetText(id);
                SupportIdMessage = "Copied.";
            }
        }

        /// <summary>The privacy page's section on the beta research data (the link under the research checkbox).</summary>
        public const string ResearchPrivacyUrl = "https://www.ninanightagent.com/privacy#research";

        /// <summary>Opens that section in the browser.</summary>
        [RelayCommand]
        private void OpenResearchPrivacy() {
            try {
                Process.Start(new ProcessStartInfo(ResearchPrivacyUrl) { UseShellExecute = true });
            } catch (Exception ex) {
                Runtime.NinaLog.Instance.Error("Could not open the privacy page", ex);
            }
        }

        /// <summary>Opens the download page in the browser. Nothing downloads or installs by itself.</summary>
        [RelayCommand]
        private void OpenUpdate() {
            if (UpdateUrl is { } url) {
                try {
                    Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                } catch (Exception ex) {
                    UpdateNotes = $"Could not open the link: {ex.Message}";
                }
            }
        }
    }
}
