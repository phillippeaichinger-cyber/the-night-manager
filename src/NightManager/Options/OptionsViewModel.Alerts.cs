using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NightManager.Core.Alerts;

namespace NightManager.Plugin.Options {
    /// <summary>
    /// "No phone can receive alerts from this PC" and "Send a test alert" (docs/ALERT-REACH.md). The warning comes
    /// with the server's answer to each check-in; the test is two signed calls, made only when the button is pressed.
    /// </summary>
    public sealed partial class OptionsViewModel {
        /// <summary>"No phone can receive alerts from this PC"; null while one can.</summary>
        [ObservableProperty]
        private string alertWarningTitle;

        /// <summary>Why, and what to do about it.</summary>
        [ObservableProperty]
        private string alertWarningText;

        /// <summary>The test's steps, one per line, each with a tick, a cross or "still waiting".</summary>
        [ObservableProperty]
        private string alertTestLines;

        /// <summary>"The alert arrived." or what went wrong.</summary>
        [ObservableProperty]
        private string alertTestSummary;

        /// <summary>"ok", "waiting" or "failed": the colour of the summary.</summary>
        [ObservableProperty]
        private string alertTestKind;

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(SendTestAlertCommand))]
        private bool alertTestBusy;

        private void RefreshAlerts() {
            var warning = service.IsPaired ? AlertReachText.For(service.AlertReach) : null;
            AlertWarningTitle = warning?.Title;
            AlertWarningText = warning?.Detail;
        }

        private bool CanSendTestAlert() => !AlertTestBusy;

        [RelayCommand(CanExecute = nameof(CanSendTestAlert))]
        private async Task SendTestAlertAsync() {
            var client = service.AlertTests();
            if (client is null) {
                ShowAlertTest(null, "Pair this PC with the app first.", "failed");
                return;
            }
            AlertTestBusy = true;
            ShowAlertTest("…  Sending the test from this PC…", "Sending…", "waiting");
            try {
                var result = await client.RunAsync(service.RigId, service.RigName, Environment.MachineName,
                    (state, waiting) => OnUi(() => ShowAlertTest(state, waiting)), CancellationToken.None);
                // What the test found is newer than the last check-in's answer.
                service.NoteAlertReach(result.AlertReach);
            } catch (Exception ex) {
                OnUi(() => ShowAlertTest($"✗  {ex.Message}", "The test was not sent.", "failed"));
            } finally {
                OnUi(() => AlertTestBusy = false);
            }
        }

        private void ShowAlertTest(AlertTestResult result, bool waiting) {
            var lines = AlertTestReport.Lines(result, waiting);
            var kind = lines.Any(l => l.Mark == AlertTestReport.Mark.Waiting) ? "waiting"
                : lines.Any(l => l.Mark == AlertTestReport.Mark.Failed) ? "failed" : "ok";
            ShowAlertTest(string.Join(Environment.NewLine, lines), AlertTestReport.Summary(result, waiting), kind);
        }

        private void ShowAlertTest(string lines, string summary, string kind) {
            AlertTestLines = lines;
            AlertTestSummary = summary;
            AlertTestKind = kind;
        }
    }
}
