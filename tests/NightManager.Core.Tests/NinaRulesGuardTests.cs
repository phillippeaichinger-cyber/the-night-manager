using System.Text.RegularExpressions;
using NUnit.Framework;

namespace NightManager.Core.Tests;

/// <summary>
/// Source guards for rules a NINA plugin must keep: no reach into NINA's or another plugin's non-public members, no
/// blocking waits in the code that runs inside NINA (only the listed, bounded background-thread sites), and the
/// description's required lines and length. They read the source files, so a new breach fails the build before review.
/// </summary>
[TestFixture]
public partial class NinaRulesGuardTests {
    /// <summary>The plugin's root folder (holds <c>src</c> and <c>manifest-description.md</c>), found from the test's own folder.</summary>
    private static readonly string Root = FindRoot();

    private static string FindRoot() {
        for (var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory); dir is not null; dir = dir.Parent) {
            if (File.Exists(Path.Combine(dir.FullName, "manifest-description.md")) && Directory.Exists(Path.Combine(dir.FullName, "src", "NightManager.Core"))) {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("The plugin's folder (with src and manifest-description.md) was not found above the test folder.");
    }

    private sealed record Line(string File, int Number, string Text);

    /// <summary>Every code line of the given source folder, without build output and without comment lines.</summary>
    private static List<Line> Code(params string[] folder) {
        var start = Path.Combine([Root, "src", .. folder]);
        Assert.That(Directory.Exists(start), Is.True, $"{start} is missing");
        var lines = new List<Line>();
        foreach (var path in Directory.EnumerateFiles(start, "*.cs", SearchOption.AllDirectories)) {
            var relative = Path.GetRelativePath(Path.Combine(Root, "src"), path).Replace('\\', '/');
            if (relative.Contains("/bin/") || relative.Contains("/obj/")) {
                continue;
            }
            var number = 0;
            foreach (var text in File.ReadLines(path)) {
                number++;
                var trimmed = text.TrimStart();
                if (trimmed.Length > 0 && !trimmed.StartsWith("//", StringComparison.Ordinal) && !trimmed.StartsWith('*')) {
                    lines.Add(new Line(relative, number, text));
                }
            }
        }
        Assert.That(lines, Is.Not.Empty, $"no source was read under {start}");
        return lines;
    }

    private static string Listed(IEnumerable<Line> lines) =>
        string.Join(Environment.NewLine, lines.Select(l => $"  {l.File}:{l.Number}: {l.Text.Trim()}"));

    // MARK: Reflection

    [GeneratedRegex(@"\bNonPublic\b|\bGetFields?\s*\(|\bGetRuntimeFields?\s*\(|\bGetNestedTypes?\s*\(|\bUnsafeAccessor|\bFieldInfo\b|\bDeclaredFields\b|\bDeclaredMethods\b|\bDeclaredProperties\b")]
    private static partial Regex NonPublicReach();

    /// <summary>Names of non-public members of NINA that older versions of this plugin read. They must not come back.</summary>
    [GeneratedRegex(@"sequenceNavigation|""factory""|""handler""|""runningItems""|""_factory""|""_handler""")]
    private static partial Regex KnownPrivateNames();

    [Test]
    public void NothingReachesIntoNonPublicMembers() {
        var found = Code().Where(l => NonPublicReach().IsMatch(l.Text) || KnownPrivateNames().IsMatch(l.Text)).ToList();
        Assert.That(found, Is.Empty,
            "A NINA plugin uses public members only: no BindingFlags.NonPublic, no fields by reflection, no private member names of NINA or another plugin. "
            + "Use the public routes (SequencerAccess) or ask upstream." + Environment.NewLine + Listed(found));
    }

    [GeneratedRegex(@"\bGet(?:Property|Properties|Method|Methods|Member|Members|Event|Events|Constructor|Constructors)\s*\(\s*(?:[^()]*\bBindingFlags\b[^()]*)\)")]
    private static partial Regex FlaggedLookup();

    [Test]
    public void EveryReflectionLookupWithFlagsIsPublicInstanceOnly() {
        var all = Code();
        var flagged = all.Where(l => l.Text.Contains("BindingFlags", StringComparison.Ordinal) && !l.Text.TrimStart().StartsWith("using ", StringComparison.Ordinal)).ToList();
        var wrong = flagged.Where(l => !FlaggedLookup().IsMatch(l.Text)
            || Regex.Matches(l.Text, @"BindingFlags\.(\w+)").Select(m => m.Groups[1].Value).Any(flag => flag is not ("Public" or "Instance"))).ToList();
        Assert.That(wrong, Is.Empty, "BindingFlags may only be Public | Instance, written in the lookup itself." + Environment.NewLine + Listed(wrong));
    }

    // MARK: Blocking waits

    [GeneratedRegex(@"\.Wait\s*\(|\.Result\b(?!\s*\()|\.GetAwaiter\s*\(\s*\)\s*\.GetResult\s*\(|\bThread\.Sleep\s*\(|\.WaitAll\s*\(|\.WaitAny\s*\(|\.WaitOne\s*\(")]
    private static partial Regex Blocking();

    /// <summary>Type names that end in ".Result": a name, not a wait.</summary>
    [GeneratedRegex(@"\b(?:PierFrame|AlertTestPaths)\.Result\b")]
    private static partial Regex ResultTypeName();

    /// <summary>
    /// The only blocking waits in the code that runs inside NINA: each is on a worker thread (never NINA's UI thread)
    /// and bounded by a time limit or a cancellation token. The number is how many lines the file may have. A new
    /// wait, or one in another file, fails: make it async (await, Dispatcher.InvokeAsync, a timeout), or add it here
    /// with the reason once it is shown to run off the UI thread.
    /// </summary>
    private static readonly Dictionary<string, int> BackgroundWaits = new(StringComparer.Ordinal) {
        // Image-save worker: waits at most 2 s for the histogram count of the frame being graded.
        ["NightManager/Runtime/NightManagerService.Histogram.cs"] = 1,
        // Camera grab worker: one wait for a frame, bounded by the grab's time limit and the token; the two WaitOne(0)
        // are polls that return at once, and frame.Result is a field, not a task.
        ["NightManager/Runtime/RtspFrameGrabber.cs"] = 4,
        // After an autofocus run: waits at most 20 s for its star measurements. Its three callers (FinishAutofocus) all
        // run on Task.Run workers: the 45 s fallback, the report watcher's read, and HandleFrame after an image is saved.
        ["NightManager/Runtime/NightManagerService.FocusSurface.cs"] = 1,
        // Image-save worker: per-channel measurement, bounded by DualBandWait and the token.
        ["NightManager/Runtime/NightManagerService.DualBand.cs"] = 3,
        // Image-save worker: optics measurement, at most 10 s.
        ["NightManager/Runtime/NightManagerService.Optics.cs"] = 1,
        // Image-save worker: exposure measurement, at most 10 s.
        ["NightManager/Runtime/NightManagerService.Exposure.cs"] = 1,
        // Image-save worker: the analysis gate (time limit and token) and the target signal, at most 5 s.
        ["NightManager/Runtime/NightManagerService.TargetSignal.cs"] = 2,
        // Image-save worker: star shape measurement, at most 5 s.
        ["NightManager/Runtime/NightManagerService.StarShape.cs"] = 2,
        // File watcher thread: short retries while NINA finishes writing its autofocus report.
        ["NightManager/Runtime/AutofocusReportWatcher.cs"] = 1,
    };

    [Test]
    public void NoBlockingWaitInsideNinaBeyondTheListedBackgroundOnes() {
        var found = Code("NightManager").Where(l => Blocking().IsMatch(ResultTypeName().Replace(l.Text, "Type"))).ToList();
        var problems = new List<string>();
        foreach (var file in found.GroupBy(l => l.File)) {
            var allowed = BackgroundWaits.GetValueOrDefault(file.Key);
            if (file.Count() > allowed) {
                problems.Add($"{file.Key}: {file.Count()} blocking wait(s), {allowed} listed" + Environment.NewLine + Listed(file));
            }
        }
        foreach (var (file, allowed) in BackgroundWaits) {
            var now = found.Count(l => l.File == file);
            if (now < allowed) {
                problems.Add($"{file}: listed with {allowed} but has {now}: lower the number in BackgroundWaits.");
            }
        }
        Assert.That(problems, Is.Empty,
            "Code inside NINA must not block a thread NINA needs (.Wait, .Result, GetAwaiter().GetResult(), Thread.Sleep). Use await, Dispatcher.InvokeAsync and a timeout."
            + Environment.NewLine + string.Join(Environment.NewLine, problems));
    }

    // MARK: Account

    /// <summary>One method's code, from its first line to the line that closes it.</summary>
    private static string Method(string file, string signature) {
        var lines = File.ReadAllLines(Path.Combine(Root, "src", "NightManager", "Runtime", file));
        var start = Array.FindIndex(lines, l => l.Contains(signature, StringComparison.Ordinal));
        Assert.That(start, Is.GreaterThanOrEqualTo(0), $"{signature} was not found in {file}");
        var close = lines[start][..^lines[start].TrimStart().Length] + "}";
        return string.Join('\n', lines.Skip(start).TakeWhile((l, i) => i == 0 || l != close));
    }

    [Test]
    public void AChangeOfAccountForgetsWhatWasKeptForTheOldOne() {
        // The service itself needs NINA to run, so its wiring is read here; what each call does is in AccountChangeTests.
        var unpair = Method("NightManagerService.cs", "public void Unpair()");
        var paste = Method("NightManagerService.cs", "public bool TrySetManualCredential(");
        var swap = Method("NightManagerService.cs", "private void SetCredential(");
        var queue = Method("NightManagerService.Account.cs", "private void ForgetOwnQueue()");
        var lanes = Method("NightManagerService.Account.cs", "private void ForgetOwnLanes()");
        var answer = Method("NightManagerService.Watch.cs", "private void NoteServerAnswer(");
        Assert.Multiple(() => {
            Assert.That(unpair.IndexOf("BeginAccountChange(null)", StringComparison.Ordinal), Is.GreaterThan(0).And.LessThan(unpair.IndexOf("credentials.Delete()", StringComparison.Ordinal)), "noted before the key goes");
            Assert.That(unpair, Does.Contain("ForgetOldAccount"));
            Assert.That(paste, Does.Contain("ForgetOldAccount()").And.Contain("accountChanged: true"));
            Assert.That(swap, Does.Contain("ForgetOwnQueue()").And.Contain("account.ForgetPlan()"));
            Assert.That(queue, Does.Contain("sync?.ForgetAccount()").And.Contain("planFeatures = PlanFeatures.Unknown").And.Contain("storageWarningsAfresh"));
            Assert.That(lanes, Does.Contain("ForgetGradingLimits()").And.Contain("sessions?.Forget()"));
            Assert.That(Method("NightManagerService.Account.cs", "private void BeginAccountChange("), Does.Contain("sync?.BeginAccountChange()"));
            Assert.That(Method("NightManagerService.cs", "private async void RunCommands("), Does.Contain("Enqueue(answer, epoch)").And.Contain("sync.AccountEpoch == epoch"));
            Assert.That(answer, Does.Contain("RigIsBehind"), "the old account's plan is not taken over after the change");
        });
    }

    // MARK: Description

    [Test]
    public void TheDescriptionKeepsItsRequiredLinesAndLength() {
        // Counted as it is published: the manifest carries the text with plain line feeds. A Windows checkout may
        // give the file CRLF line ends, which are not part of the description (they made this 10,026 on GitHub's
        // Windows runner for a text of 9,983).
        var text = File.ReadAllText(Path.Combine(Root, "manifest-description.md")).Replace("\r\n", "\n").Trim();
        Assert.That(text.Length, Is.LessThan(10_000), "NINA's plugin list takes a description of under 10,000 characters.");
        Assert.That(text, Does.Not.Contain("\r"), "no stray carriage return in the description");
        Assert.That(text, Does.Contain("AI-assisted coding"), "the description says the plugin is built with AI-assisted coding");
        Assert.That(text, Does.Contain("All code has been reviewed and tested by the author."));
    }

    [Test]
    public void ThePluginFileCarriesThePublishedDescription() {
        // NINA reads the installed plugin's description from the file itself; it was empty up to 2.5.7, without the
        // AI-assistance line the manifest has (a fault the plugin list's reviewer names).
        var props = System.Xml.Linq.XDocument.Load(Path.Combine(Root, "Plugin.props"));
        var text = props.Descendants("PluginLongDescription").Single();
        Assert.That(text.Value, Does.Contain("ReadAllText('$(MSBuildThisFileDirectory)manifest-description.md')"));
        Assert.That(text.Attribute("Condition")?.Value, Is.EqualTo("'$(MSBuildProjectName)' == 'NightManager'"));
        Assert.That(props.Descendants("AssemblyMetadata").Single(m => m.Attribute("Include")?.Value == "LongDescription").Attribute("Value")?.Value,
            Is.EqualTo("$(PluginLongDescription)"));
    }
}
