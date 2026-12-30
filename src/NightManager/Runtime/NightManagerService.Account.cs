using System.IO;
using NightManager.Core.Plans;
using NightManager.Core.Sync;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// Forgetting the old account. When this PC is unpaired, or paired with another observatory than the one its data
    /// was collected for, everything waiting to be sent and everything stored for the old account is deleted, in every
    /// profile folder on the PC; the live lane and the hub link stop and start again only for the new pairing; and
    /// the home Wi-Fi link gets a new key and certificate. Nothing collected for one account reaches another.
    /// The record of which observatory the data belongs to is <see cref="AccountMemory"/>.
    /// </summary>
    public sealed partial class NightManagerService {
        private AccountMemory account;
        /// <summary>At start, files of an earlier account could not be deleted: the queue forgets them once it is open.</summary>
        private bool staleQueueAtStart;
        /// <summary>At start, the account had changed meanwhile: the old account's limits go once the settings are read.</summary>
        private bool staleLimitsAtStart;

        /// <summary>At start: the account changed while this profile's NINA was closed.</summary>
        private void ForgetStaleRigFolder() {
            try {
                if (account.RigIsBehind(dataDirectory)) {
                    staleLimitsAtStart = true;
                    if (AccountMemory.ForgetRig(dataDirectory) == 0) {
                        account.MarkRig(dataDirectory);
                    } else {
                        // A file is held by another program: once the queue is open it is put aside or held, so
                        // nothing of it is sent (see Start), and the deletion is tried again in the background.
                        staleQueueAtStart = true;
                        NinaLog.Instance.Warning("Some files kept for an earlier account could not be deleted (another program is using them). They are not sent, and are tried again.");
                    }
                }
            } catch (Exception ex) {
                NinaLog.Instance.Warning($"Could not check which account this profile's data belongs to: {ex.Message}");
            }
        }

        private readonly object accountWorkGate = new();
        private Task accountWork = Task.CompletedTask;
        /// <summary>Above zero while this instance is itself changing the account: it does not follow its own change.</summary>
        private int accountChangesInHand;
        private DateTimeOffset lastFollowedAt = DateTimeOffset.MinValue;

        /// <summary>
        /// Account changes run one after the other on a background thread, never on NINA's own: deleting a long queue
        /// and restarting the connections takes time. The caller is not held up; pairing awaits the returned task.
        /// </summary>
        private Task ChangeAccountAsync(Action change) {
            lock (accountWorkGate) {
                accountWork = accountWork.ContinueWith(_ => {
                    Interlocked.Increment(ref accountChangesInHand);
                    try {
                        change();
                    } catch (Exception ex) {
                        NinaLog.Instance.Error("The change of account did not complete", ex);
                    } finally {
                        Interlocked.Decrement(ref accountChangesInHand);
                    }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                return accountWork;
            }
        }

        /// <summary>The first step, before the key is touched: every NINA instance on the PC finds its folder behind from now on.</summary>
        private void BeginAccountChange(string nextObservatoryId) {
            // An answer still on its way, and commands still running, are the old account's from this moment.
            sync?.BeginAccountChange();
            try {
                account.Begin(nextObservatoryId);
            } catch (Exception ex) {
                NinaLog.Instance.Warning($"Could not note the change of account: {ex.Message}");
            }
        }

        /// <summary>
        /// Here, where Unpair was pressed or pairing finished (after <see cref="BeginAccountChange"/>): the live lane
        /// and the hub link stop first, then every profile folder is emptied, then this instance forgets.
        /// Runs on the background thread of <see cref="ChangeAccountAsync"/>.
        /// </summary>
        private void ForgetOldAccount() {
            // First of all nothing more goes out live: the lane has its own sign-in for the old observatory.
            lock (lifecycleGate) {
                if (started) {
                    try {
                        StopHub();
                        StopLive();
                    } catch (Exception ex) {
                        NinaLog.Instance.Warning($"Could not stop the live connections: {ex.Message}");
                    }
                }
            }
            var left = 0;
            try {
                left = account.ForgetRigs();
            } catch (Exception ex) {
                left = 1;
                NinaLog.Instance.Warning($"Could not delete every profile's data for the old account: {ex.Message}");
            }
            try {
                // The home Wi-Fi link: phones of the old account hold its key and certificate. Both are made anew.
                File.Delete(LocalLinkPath);
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                NinaLog.Instance.Warning($"Could not delete the local link key: {ex.Message}");
            }
            ForgetSupportId();
            ForgetOwnQueue();
            ForgetOwnLanes();
            NinaLog.Instance.Info(left == 0
                ? "The account changed: everything waiting to be sent or stored for the old one was deleted."
                : $"The account changed. {left} file(s) kept for the old one could not be deleted yet (another program is using them); they are not sent, and are tried again.");
        }

        /// <summary>The generation a held queue was forgotten for: its folder is marked when the queue is empty at last.</summary>
        private string heldGeneration;
        private int queuePurging;
        private volatile bool purgeAgain;

        /// <summary>
        /// Deletes, off NINA's own thread, what the queue put aside. While the queue is held (a folder could not be
        /// put aside because another program has a file open) nothing from it is sent; this keeps trying every 30
        /// seconds until the old items are gone, then the queue works again.
        /// </summary>
        private void StartQueuePurge() {
            purgeAgain = true;
            if (Interlocked.Exchange(ref queuePurging, 1) == 0) {
                _ = Task.Run(PurgeQueueAsync);
            }
        }

        private async Task PurgeQueueAsync() {
            try {
                var token = lifetime.Token;
                var warned = false;
                while (!token.IsCancellationRequested) {
                    purgeAgain = false;
                    var engine = sync;
                    var left = engine?.PurgeForgotten() ?? 0;
                    if (left == 0 && engine?.QueueHeld != true) {
                        if (Interlocked.Exchange(ref heldGeneration, null) is { } generation) {
                            account.MarkRig(dataDirectory, generation);
                            NinaLog.Instance.Info("The items kept for the old account are gone; the queue works again.");
                        }
                        if (!purgeAgain) {
                            return;
                        }
                        continue;
                    }
                    if (!warned) {
                        warned = true;
                        NinaLog.Instance.Warning($"{left} file(s) kept for the old account could not be deleted yet (another program is using them). They are not sent. Trying again every 30 seconds.");
                        if (engine?.QueueHeld == true) {
                            try {
                                NINA.Core.Utility.Notification.Notification.ShowWarning(
                                    "Night Manager could not yet remove some items kept for the old account (another program is using the files). They will not be sent, and nothing new is queued until they are gone. It keeps trying; restart NINA if this message returns.");
                            } catch (Exception) {
                            }
                        }
                    }
                    await Task.Delay(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
                }
            } catch (OperationCanceledException) {
            } catch (Exception ex) {
                NinaLog.Instance.Warning($"Could not finish deleting the old account's items: {ex.Message}");
            } finally {
                Interlocked.Exchange(ref queuePurging, 0);
            }
        }

        /// <summary>
        /// Looked at on every check of the key file (every 5 seconds at most), under the key's lock, before the key is
        /// handed out. This profile's folder is behind when the account changed in another NINA instance, or when a
        /// deletion here failed. What this instance holds goes when it also sees the key changed or gone: not while it
        /// still holds the old key, or what it queued after that would cross to the new account. The lanes follow at
        /// once on another thread (they may wait for work in progress, and this is called from many places).
        /// </summary>
        private void FollowAccountChange(bool keyChanged) {
            try {
                if (account is null || dataDirectory is null || Volatile.Read(ref accountChangesInHand) > 0) {
                    return;
                }
                if (!keyChanged && credential is not null) {
                    return;
                }
                // Without a key change (unpaired, or a deletion that failed): looked at again at most once a minute.
                var now = DateTimeOffset.UtcNow;
                if (!keyChanged && now - lastFollowedAt < TimeSpan.FromMinutes(1)) {
                    return;
                }
                if (!account.RigIsBehind(dataDirectory)) {
                    return;
                }
                lastFollowedAt = now;
                ForgetOwnQueue();
                _ = Task.Run(ForgetOwnLanes);
                NinaLog.Instance.Info("The account changed: this NINA deleted what it held for the old one.");
            } catch (Exception ex) {
                NinaLog.Instance.Warning($"Could not follow the change of account: {ex.Message}");
            }
        }

        /// <summary>
        /// The quick part, never waiting and safe under the key's lock on any thread: the queue's folders are renamed
        /// aside (deleted afterwards in the background), the command lists go, and what the old server said is forgotten.
        /// </summary>
        private void ForgetOwnQueue() {
            // Read first: if the account changes once more before the mark is written, the folder stays behind.
            var generation = account.Generation;
            var clean = sync?.ForgetAccount() ?? true;
            commands?.Forget();
            ForgetAlertReach();
            // Everything counts as included until the new account's first answer; the drive warnings start afresh.
            planFeatures = PlanFeatures.Unknown;
            Interlocked.Exchange(ref storageWarningsAfresh, 1);
            if (clean) {
                try {
                    account.MarkRig(dataDirectory, generation);
                } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                    NinaLog.Instance.Warning($"Could not note the change of account: {ex.Message}");
                }
            } else {
                // Held: nothing is sent from the queue until the background has emptied it. Marked then.
                heldGeneration = generation;
            }
            StartQueuePurge();
        }

        /// <summary>
        /// The live lane (it has its own sign-in for the old observatory) and the hub link stop; the session, night
        /// log, recorder and best subs are dropped; the home link starts again with the new key. The live lane then
        /// waits for the first check-in under a new key; the hub link starts when that answer says so.
        /// </summary>
        private void ForgetOwnLanes() {
            lock (lifecycleGate) {
                if (!started) {
                    return;
                }
                try {
                    StopHub();
                    StopLive();
                    ForgetGradingLimits();
                    nextCatalog = DateTimeOffset.MinValue;
                    sessions?.Forget();
                    if (watch is not null) {
                        watch.SessionId = null;
                    }
                    AccountMemory.ForgetStores(dataDirectory);
                    bestSubStore = null;
                    // The recorder's memory of tonight is the old account's too: a new, empty one.
                    StopRecorder();
                    StartRecorder();
                    localCertificate = null;
                    localKey = null;
                    localControlKey = null;
                    StopLocalLink();
                    StartLocalLink();
                    StartLive(lifetime.Token);
                } catch (Exception ex) {
                    NinaLog.Instance.Warning($"Could not restart the live connections after the change of account: {ex.Message}");
                }
            }
            sync?.Wake();
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>A check-in named the observatory of the current key: remembered for the next pairing.</summary>
        private void NoteAccount() {
            try {
                if (sync?.ObservatoryId is { Length: > 0 } id && account is not null && !account.RigIsBehind(dataDirectory)) {
                    account.Confirm(id);
                }
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Account record not updated: {ex.Message}");
            }
        }
    }
}
