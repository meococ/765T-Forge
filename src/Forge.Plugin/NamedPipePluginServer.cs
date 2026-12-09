using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Autodesk.AutoCAD.ApplicationServices;
using Forge.Shared;

namespace Forge.Plugin;

public sealed class NamedPipePluginServer : IDisposable
{
    private const uint WmNull = 0x0000;
    private const int MaxConcurrentPipeClients = 16;

    [DllImport("user32.dll", SetLastError = false)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    // Document-free dispatch is decided by Forge.Shared.DocumentContextPolicy.Route (D13): the
    // document-free tool set and both fail-fast codes live there. Every lane authenticates via
    // PluginCommandProcessor.VerifyToken before routing (review-wp2-r1 finding 1).
    private readonly ForgeEnvironment _environment;
    private readonly PluginCommandProcessor _processor;
    private readonly SemaphoreSlim _mainThreadGate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _loop;
    // review-d14-r1 F6: mirrors the in-flight DGN runs from the Idle lane so Terminate can
    // drop their temp documents and the scoped sysvars at program close — managed plugins
    // cannot be unloaded mid-session, so program close is the only drain trigger. A set,
    // not a single slot: after a watchdog timeout a second import can pend while an
    // earlier run still finishes, and both must drain (review-d14-r2 M1/N2). Touched only
    // on the AutoCAD main thread (the Idle lane and Terminate's Dispose), so no locking.
    private readonly HashSet<PluginCommandProcessor.DgnImportRun> _pendingDgnRuns = new();

    public NamedPipePluginServer(ForgeEnvironment environment, PluginCommandProcessor processor)
    {
        _environment = environment;
        _processor = processor;
    }

    /// <summary>
    /// Per-request watchdog deadline, kept five seconds ahead of the MCP client's response
    /// timeout so the plugin, not the client, names the failure. Work AutoCAD has already
    /// started still runs to completion (the client's read-back-after-timeout protocol still
    /// applies); only callbacks that never got dispatched are refused as stale, so an
    /// abandoned write cannot execute long after its caller gave up.
    /// </summary>
    private TimeSpan RequestDeadline => TimeSpan.FromSeconds(
        Math.Max(5, _environment.PluginResponseTimeoutSeconds - 5));

    public void Start()
    {
        if (_loop is not null)
        {
            return;
        }

        _loop = Task.Run(() => AcceptLoopAsync(_shutdown.Token));
        _ = _loop.ContinueWith(
            t => TryWriteEditorMessage($"\n[765T-Forge] Pipe loop fault: {t.Exception?.GetBaseException().Message}"),
            TaskContinuationOptions.OnlyOnFaulted);
    }

    public void Dispose()
    {
        // Cancel but do not dispose the CTS: the accept loop may be parked in Task.Delay on
        // this token, and an ObjectDisposedException here would kill the loop silently
        // during teardown.
        _shutdown.Cancel();

        // review-d14-r1 F6: a pending DGN run holds its temp document and the
        // FILEDIA/DGNIMPORTMODE/PROXYNOTICE scopes; program close mid-leg would leak them
        // into the next session (all three are profile/registry-persisted). This drain
        // assumes callers are on the AutoCAD main thread — Terminate qualifies — because
        // CleanupDgnImport touches documents and sysvars. Drain every pending run
        // (review-d14-r2 M1: a watchdog-timeout retry can leave two pending). Snapshot
        // and clear first: a document call inside the drain can pump a nested Idle tick
        // that removes its own run from the set; cleanup stays idempotent on a re-drain.
        // Abandoned keeps a late context grant from starting the write.
        var pendingDgnRuns = _pendingDgnRuns.ToArray();
        _pendingDgnRuns.Clear();
        foreach (var pendingDgnRun in pendingDgnRuns)
        {
            pendingDgnRun.Abandoned = true;
            _processor.CleanupDgnImport(pendingDgnRun);
        }
    }

    private static void TryWriteEditorMessage(string message)
    {
        try
        {
            Application.DocumentManager.MdiActiveDocument?.Editor.WriteMessage(message);
        }
        catch
        {
            // The editor can be unavailable (Start tab, shutdown) — logging must never be
            // what kills the loop.
        }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        var activeHandlers = new List<Task>();
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                activeHandlers.RemoveAll(t => t.IsCompleted);
                pipe = CreatePipe();
                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                var connectedPipe = pipe;
                pipe = null; // Ownership transferred to client task
                activeHandlers.Add(HandleClientConnectionAsync(connectedPipe, cancellationToken));
            }
            catch (OperationCanceledException)
            {
                pipe?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                pipe?.Dispose();
                TryWriteEditorMessage($"\n[765T-Forge] Pipe error: {ex.Message}");
                // A persistent failure (e.g. another process holding the pipe name) must not
                // turn into a tight retry spin.
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task HandleClientConnectionAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
    {
        try
        {
            await HandleRequestAsync(pipe, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            TryWriteEditorMessage($"\n[765T-Forge] Client handler error: {ex.Message}");
        }
        finally
        {
            pipe.Dispose();
        }
    }

    private static void WakeAutoCadMessagePump()
    {
        try
        {
            var hwnd = Application.MainWindow.Handle;
            if (hwnd != IntPtr.Zero)
            {
                PostMessage(hwnd, WmNull, IntPtr.Zero, IntPtr.Zero);
            }
        }
        catch
        {
            // Ignore when MainWindow is not yet initialized or tearing down.
        }
    }

    private NamedPipeServerStream CreatePipe()
    {
        var pipeSecurity = new PipeSecurity();
        var user = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("Could not resolve current Windows user SID.");
        pipeSecurity.AddAccessRule(new PipeAccessRule(
            user,
            PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance,
            AccessControlType.Allow));

        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        pipeSecurity.AddAccessRule(new PipeAccessRule(
            system,
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

#if NETFRAMEWORK
        return new NamedPipeServerStream(
            _environment.PipeName,
            PipeDirection.InOut,
            MaxConcurrentPipeClients,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            4096,
            4096,
            pipeSecurity);
#else
        return NamedPipeServerStreamAcl.Create(
            _environment.PipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: MaxConcurrentPipeClients,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 0,
            outBufferSize: 0,
            pipeSecurity);
#endif
    }

    private async Task HandleRequestAsync(Stream pipe, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true)
        {
            AutoFlush = true
        };

        // A client that connects and never writes must not hold the single pipe instance
        // forever — bound the request line like the work itself, and cap length at 16 MB.
        using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        readDeadline.CancelAfter(RequestDeadline);
        string? line = null;
        ForgeCommand? command = null;
        ForgeResult? earlyFailure = null;
        try
        {
            line = await ReadBoundedLineAsync(reader, 16 * 1024 * 1024, readDeadline.Token).ConfigureAwait(false);
        }
        catch (InvalidDataException ex)
        {
            earlyFailure = ForgeResult.Failure("", "request_too_large", ex.Message);
        }

        if (earlyFailure is null && string.IsNullOrWhiteSpace(line))
        {
            earlyFailure = ForgeResult.Failure("", "empty_request", "No command was received over the named pipe.");
        }
        else if (earlyFailure is null)
        {
            try
            {
                command = JsonSerializer.Deserialize<ForgeCommand>(line!, ForgeJson.Options);
                if (command is null)
                {
                    earlyFailure = ForgeResult.Failure("", "invalid_request", "Command JSON could not be parsed.");
                }
            }
            catch (Exception ex)
            {
                earlyFailure = ForgeResult.Failure("", "request_failed", ex.Message);
            }
        }

        ForgeResult result;
        if (command is null)
        {
            result = earlyFailure ?? ForgeResult.Failure("", "invalid_request", "Command could not be processed.");
        }
        else
        {
            await _mainThreadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Long-running tools emit forge_progress lines through this reporter; the Forge
                // server skips them while reading the reply and forwards them as MCP progress.
                // compat-progress-flag: emit ONLY when the request asks for it — servers older
                // than core v2 read exactly one line and would take a progress line as the reply.
                PluginCommandProcessor.Progress = command.Progress
                    ? new PipeProgressReporter(writer, command.Id)
                    : null;
                Task<ForgeResult> work;
                try
                {
                    work = ExecuteOnMainThreadAsync(command);
                    WakeAutoCadMessagePump();
                }
                catch (Exception ex)
                {
                    work = Task.FromResult(ForgeResult.Failure(command.Id, "plugin_exception", ex.Message));
                }

                result = await AwaitWithWatchdogAsync(work, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                PluginCommandProcessor.Progress = null;
                _mainThreadGate.Release();
            }
        }

        try
        {
            var json = JsonSerializer.Serialize(result, ForgeJson.Options);
            await writer.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception writeEx)
        {
            // The client may have timed out and dropped its end; when the pipe is still alive
            // (a result that failed to serialize, e.g. NaN/Infinity under strict JSON) report
            // the failure as a typed error instead of closing with no reply.
            TryWriteEditorMessage($"\n[765T-Forge] Reply write failed: {writeEx.Message}");
            try
            {
                var fallback = JsonSerializer.Serialize(
                    ForgeResult.Failure(result.Id, "reply_failed",
                        $"The command completed but its reply could not be sent: {writeEx.Message}"),
                    ForgeJson.Options);
                await writer.WriteLineAsync(fallback.AsMemory(), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // The pipe really is gone — the accept loop disposes it and keeps serving.
            }
        }
    }

    private async Task<ForgeResult> AwaitWithWatchdogAsync(Task<ForgeResult> work, CancellationToken cancellationToken)
    {
        var deadline = RequestDeadline;
        using var pumpCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pumpTask = PumpIdleWakeupsAsync(work, pumpCts.Token);
        try
        {
            var completed = await Task.WhenAny(work, Task.Delay(deadline, cancellationToken)).ConfigureAwait(false);
            if (completed == work)
            {
                return await work.ConfigureAwait(false);
            }

            // Propagates OperationCanceledException on shutdown; an elapsed deadline falls through
            // to the typed timeout below.
            await completed.ConfigureAwait(false);
            return ForgeResult.Failure(
                "",
                "plugin_request_timeout",
                $"The plugin abandoned the request after {deadline.TotalSeconds:0}s because AutoCAD did not return a result.",
                "Do not blindly retry non-idempotent writes. Call forge_qa_readback_after_timeout to check whether the operation committed, or raise FORGE_PLUGIN_RESPONSE_TIMEOUT_SECONDS for long-running tools.");
        }
        finally
        {
            pumpCts.Cancel();
            try { await pumpTask.ConfigureAwait(false); } catch { /* ignore cancellation */ }
        }
    }

    private static async Task PumpIdleWakeupsAsync(Task work, CancellationToken cancellationToken)
    {
        while (!work.IsCompleted)
        {
            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            if (!work.IsCompleted)
            {
                WakeAutoCadMessagePump();
            }
        }
    }

    private Task<ForgeResult> ExecuteOnMainThreadAsync(ForgeCommand command)
    {
        // review-wp2-r1 finding 1 (D13): authenticate BEFORE any routing — the zero-document lane
        // and the fail-fast refusals used to answer unauthenticated (an ok health answer and no
        // audit record). A bad token now gets `unauthorized` on every lane; Process re-checks it
        // for the lanes that run through it.
        if (_processor.VerifyToken(command) is { } unauthorized)
        {
            return Task.FromResult(unauthorized);
        }

        // smoke-r2 D13: the Shared decision table decides BEFORE any marshal. Zero documents means a
        // command context can never exist, so document tools fail fast instead of wedging the pipe
        // for the whole timeout; document-free tools ride the Idle marshal into the real handlers
        // (token check, audit record and every Process gate apply there); a missing active document
        // with open documents keeps the no_command_context refusal. The dispatch itself must never
        // depend on AutoCAD going idle.
        var documentCount = Application.DocumentManager.Count;
        var hasActiveDocument = Application.DocumentManager.MdiActiveDocument is not null;
        switch (DocumentContextPolicy.Route(command.Tool, documentCount, hasActiveDocument))
        {
            case DocDispatchDecision.ApplicationLane:
                // Creating, opening or switching the active drawing must happen in application
                // context, never inside a document command context (fix-smoke-20261029 D1).
                return ExecuteDocActivateWhenIdleAsync(command);

            case DocDispatchDecision.ZeroDocumentLane:
            case DocDispatchDecision.IdleLane:
                // Every handler in DocumentContextPolicy.ZeroDocumentTools is document-free, so at
                // zero documents the real Health()/ListOpenDocuments()/Version()/store/sysvar
                // handlers answer through Process — with the audit record written.
                return ExecuteWhenIdleAsync(command);

            case DocDispatchDecision.FailNoActiveDocument:
                // review-wp2-r2 Q2: authenticated refusals write the same audit record Process
                // would — the call was verified, so it must exist in the audit trail.
                return Task.FromResult(ForgeResult.Failure(
                    command.Id,
                    "no_active_document",
                    "AutoCAD has no open document (Start tab): there is no document to run this tool on.",
                    "Create or open a drawing first (forge_doc_new, forge_doc_open), then retry; forge_system_health, forge_system_version and forge_doc_list_open still answer.",
                    _processor.AuditRefusal(command, "no_active_document")));

            case DocDispatchDecision.FailNoCommandContext:
                return Task.FromResult(ForgeResult.Failure(
                    command.Id,
                    "no_command_context",
                    "Documents are open but none is active (the Start tab has focus): there is no command context to execute this tool in.",
                    "Activate a drawing first (forge_doc_activate) or click its window in AutoCAD, then retry.",
                    _processor.AuditRefusal(command, "no_command_context")));

            default:
                return ExecuteInCommandContextAsync(command);
        }
    }

    private Task<ForgeResult> ExecuteInCommandContextAsync(ForgeCommand command)
    {
        var tcs = new TaskCompletionSource<ForgeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedAt = ForgeCompat.TickCount64();
        var staleAfterMs = (long)RequestDeadline.TotalMilliseconds;

        // The dispatcher's ExecutionResult is deliberately discarded (it is not a Task and the
        // tcs carries the outcome). If the dispatch itself faults before the callback runs, the
        // tcs stays incomplete and the watchdog answers the client with plugin_request_timeout.
        Application.DocumentManager.ExecuteInCommandContextAsync(_ =>
        {
            try
            {
                if (ForgeCompat.TickCount64() - startedAt >= staleAfterMs)
                {
                    // The watchdog has already answered the client; starting now could commit
                    // a write long after its caller gave up.
                    tcs.TrySetResult(ForgeResult.Failure(
                        command.Id,
                        "plugin_request_stale",
                        "The request was abandoned by the plugin watchdog before AutoCAD started it; nothing was executed."));
                    return Task.CompletedTask;
                }

                var current = Application.DocumentManager.MdiActiveDocument;
                Document? doc;

                if (!string.IsNullOrWhiteSpace(command.Document))
                {
                    var matches = ResolveDocuments(command.Document);
                    if (matches.Count == 0)
                    {
                        tcs.TrySetResult(ForgeResult.Failure(command.Id, "document_not_found", $"Open document not found: {command.Document}"));
                        return Task.CompletedTask;
                    }

                    if (matches.Count > 1)
                    {
                        tcs.TrySetResult(ForgeResult.Failure(
                            command.Id,
                            "ambiguous_document",
                            $"Multiple open documents match '{command.Document}'.",
                            "Pass the full drawing path; use forge_doc_list_open to see exact names."));
                        return Task.CompletedTask;
                    }

                    doc = matches[0];
                }
                else
                {
                    doc = current;
                }

                if (doc is null && !command.Tool.Equals("forge_doc_open", StringComparison.OrdinalIgnoreCase))
                {
                    tcs.TrySetResult(ForgeResult.Failure(command.Id, "no_active_document", "No active AutoCAD document is available."));
                    return Task.CompletedTask;
                }

                if (doc is not null)
                {
                    // Only touch the active document when the command genuinely targets a
                    // different drawing. Assigning MdiActiveDocument from a command context is
                    // risky, so avoid it entirely on the common same-document path.
                    var switched = !ReferenceEquals(doc, current);
                    if (switched)
                    {
                        Application.DocumentManager.MdiActiveDocument = doc;
                    }

                    try
                    {
                        using (doc.LockDocument())
                        {
                            tcs.TrySetResult(_processor.Process(command));
                        }
                    }
                    finally
                    {
                        if (switched && current is not null)
                        {
                            try
                            {
                                Application.DocumentManager.MdiActiveDocument = current;
                            }
                            catch
                            {
                                // Best-effort restore of the previously active document.
                            }
                        }
                    }
                }
                else
                {
                    tcs.TrySetResult(_processor.Process(command));
                }
            }
            catch (Exception ex)
            {
                tcs.TrySetResult(ForgeResult.Failure(command.Id, "plugin_exception", ex.Message));
            }

            return Task.CompletedTask;
        }, null);

        return tcs.Task;
    }

    private Task<ForgeResult> ExecuteWhenIdleAsync(ForgeCommand command)
    {
        var tcs = new TaskCompletionSource<ForgeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedAt = ForgeCompat.TickCount64();
        var staleAfterMs = (long)RequestDeadline.TotalMilliseconds;

        void OnIdle(object? sender, EventArgs e)
        {
            Application.Idle -= OnIdle;
            try
            {
                if (ForgeCompat.TickCount64() - startedAt >= staleAfterMs)
                {
                    tcs.TrySetResult(ForgeResult.Failure(
                        command.Id,
                        "plugin_request_stale",
                        "The request was abandoned by the plugin watchdog before AutoCAD went idle; nothing was executed."));
                    return;
                }

                tcs.TrySetResult(_processor.Process(command));
            }
            catch (Exception ex)
            {
                tcs.TrySetResult(ForgeResult.Failure(command.Id, "plugin_exception", ex.Message));
            }
        }

        Application.Idle += OnIdle;
        return tcs.Task;
    }

    /// <summary>
    /// forge_doc_activate / forge_doc_new / forge_doc_open / forge_doc_close: run on the Idle marshal (application
    /// context). The first idle tick runs the processor (safety, audit, the action and a first
    /// read-back); if AutoCAD has not reported the switch yet, later idle ticks re-read the active
    /// document — matched by reference to the target Document — for up to two seconds (activate) or
    /// until five seconds before the request deadline (new/open), so the reply states what is really
    /// active.
    /// </summary>
    private Task<ForgeResult> ExecuteDocActivateWhenIdleAsync(ForgeCommand command)
    {
        var tcs = new TaskCompletionSource<ForgeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedAt = ForgeCompat.TickCount64();
        var staleAfterMs = (long)RequestDeadline.TotalMilliseconds;
        ForgeResult? first = null;
        var claimed = false;
        PluginCommandProcessor.DgnImportRun? dgnRun = null;
        long pollUntil = 0;

        void Finish(ForgeResult result)
        {
            Application.Idle -= OnIdle;
            tcs.TrySetResult(result);
        }

        void OnIdle(object? sender, EventArgs e)
        {
            try
            {
                if (dgnRun is not null)
                {
                    // D14: -DGNIMPORT runs inside the temp document's command context. A leg that
                    // never got dispatched by the deadline is marked abandoned BEFORE its context
                    // can arrive, so a late grant cannot commit an import after the caller gave
                    // up; a leg that already started runs to completion, matching the watchdog's
                    // read-back-after-timeout contract.
                    if (!dgnRun.LegFinished)
                    {
                        if (!dgnRun.LegStarted && ForgeCompat.TickCount64() - startedAt >= staleAfterMs)
                        {
                            dgnRun.Abandoned = true;
                            var timedOutRun = dgnRun;
                            dgnRun = null;
                            // review-d14-r2 M1: remove only this lane's mirror entry — a
                            // second import's run may still be pending in the set.
                            _pendingDgnRuns.Remove(timedOutRun);
                            Finish(_processor.EndDgnImport(command, timedOutRun, contextTimedOut: true));
                        }

                        return;
                    }

                    if (!dgnRun.ContextRestored)
                    {
                        // D14-quiescence: the leg queued its ordering proof + sysvar
                        // restore onto the application context; it lands only after the
                        // command session fully unwound. Answering before ContextRestored
                        // is exactly the mid-teardown close that wedged quiescence
                        // (artifacts/d14/fail-evidence-20261030.md) — keep waiting, bounded
                        // by the same deadline as the leg itself.
                        if (ForgeCompat.TickCount64() - startedAt >= staleAfterMs)
                        {
                            var stalledRun = dgnRun;
                            dgnRun = null;
                            // Deliberately NOT removed from _pendingDgnRuns: nothing owns
                            // the leftover document's close now (the callback holds only
                            // sysvars) — the Terminate drain is the fallback.
                            Finish(_processor.EndDgnImport(command, stalledRun, restoreTimedOut: true));
                        }

                        return;
                    }

                    if (!dgnRun.SettleArmed)
                    {
                        // D14-quiescence r4 (artifacts/d14/fail-evidence-r3-20261031.md):
                        // CloseAndDiscard can run on an Idle tick (pre-fix evidence) but
                        // NOT inside the app-context callback and NOT on the tick that
                        // first observes ContextRestored — r3's in-lane attempt failed
                        // there too. Arm now and let one full quiescent cycle pass before
                        // the first close attempt on the NEXT tick.
                        dgnRun.SettleArmed = true;
                        return;
                    }

                    // Settled: attempt the document restore. The close may pump a nested
                    // Idle raise — RestoreInFlight makes that raise return early instead
                    // of retrying the same close concurrently.
                    if (!dgnRun.RestoreInFlight)
                    {
                        var closed = false;
                        dgnRun.RestoreInFlight = true;
                        try
                        {
                            closed = _processor.TryRestoreDgnDocument(dgnRun);
                        }
                        finally
                        {
                            dgnRun.RestoreInFlight = false;
                        }

                        if (!closed && ForgeCompat.TickCount64() - startedAt < staleAfterMs)
                        {
                            // Each settled tick gets a retry until the deadline — extra
                            // settle cycles cost nothing and the lane never blocks.
                            return;
                        }

                        // Close landed, or the deadline ran out (EndDgnImport then maps
                        // TempClosed:false to dgn_temp_document_leaked — a failure, not
                        // ok:true with a footnote).
                        var finishedRun = dgnRun;
                        dgnRun = null;
                        if (closed)
                        {
                            // review-d14-r2 M1: remove only this lane's mirror entry — a
                            // second import's run may still be pending in the set. On the
                            // leaked path the run stays mirrored so the Terminate drain
                            // can still attempt the leftover document's close.
                            _pendingDgnRuns.Remove(finishedRun);
                        }
                        Finish(_processor.EndDgnImport(command, finishedRun));
                    }

                    return;
                }

                if (first is null)
                {
                    // review-wp2-r2 Q1: claim the command BEFORE Process runs. first stays null
                    // for the whole synchronous Process call, so a nested Application.Idle raise
                    // during a message-pumping call inside it (Documents.Add / MdiActiveDocument
                    // in forge_dgn_import) would otherwise re-enter and run the same command twice —
                    // a second temp document + -DGNIMPORT. Already-started work runs to
                    // completion, so a nested raise returns regardless of the deadline.
                    if (claimed)
                    {
                        return;
                    }

                    if (ForgeCompat.TickCount64() - startedAt >= staleAfterMs)
                    {
                        Finish(ForgeResult.Failure(
                            command.Id,
                            "plugin_request_stale",
                            "The request was abandoned by the plugin watchdog before AutoCAD went idle; nothing was executed."));
                        return;
                    }

                    claimed = true;
                    first = _processor.Process(command);
                    if (first.Data is PluginCommandProcessor.DgnImportRun run)
                    {
                        // The DGN import queued its command leg — wait for it on later idle
                        // ticks instead of answering the sentinel.
                        run.AuditId = first.AuditId;
                        dgnRun = run;
                        _pendingDgnRuns.Add(run);
                        first = null;
                        return;
                    }

                    if (first.Ok || first.Error?.Code is not { } code || !DocumentContextPolicy.UnconfirmedCodes.Contains(code) ||
                        first.Data is not (PluginCommandProcessor.DocActivateReadBack or PluginCommandProcessor.DocCloseReadBack))
                    {
                        Finish(first);
                        return;
                    }

                    pollUntil = Math.Max(ForgeCompat.TickCount64() + DocumentContextPolicy.ActivatePollMs, startedAt + DocumentContextPolicy.PollWindowMs(command.Tool, staleAfterMs));
                    return;
                }

                var reread = (first.Data is PluginCommandProcessor.DocCloseReadBack closing
                    ? PluginCommandProcessor.ReadBackClosedDocument(command.Id, closing)
                    : PluginCommandProcessor.ReadBackActiveDocument(command.Id, (PluginCommandProcessor.DocActivateReadBack)first.Data!)) with { AuditId = first.AuditId };
                if (reread.Ok || ForgeCompat.TickCount64() >= pollUntil)
                {
                    Finish(reread);
                }
            }
            catch (Exception ex)
            {
                Finish(ForgeResult.Failure(command.Id, "plugin_exception", ex.Message));
            }
        }

        Application.Idle += OnIdle;
        return tcs.Task;
    }

    private static IReadOnlyList<Document> ResolveDocuments(string document)
    {
        // Match by full path when the caller gave a rooted path, otherwise by exact file
        // name (DocumentMatcher, shared with forge_doc_activate). A loose suffix match could
        // silently select the wrong drawing (e.g. "1.dwg" matching "plan1.dwg"), so we never do
        // that. If more than one open document matches, the caller reports ambiguity instead of
        // guessing.
        var docs = Application.DocumentManager.Cast<Document>().ToList();
        var indices = DocumentMatcher.Match(docs.Select(d => d.Name).ToList(), document);
        return indices.Select(i => docs[i]).ToList();
    }

    private static async Task<string?> ReadBoundedLineAsync(StreamReader reader, int maxChars, CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();
        var buf = new char[4096];
        while (true)
        {
#if NETFRAMEWORK
            var readTask = reader.ReadAsync(buf, 0, buf.Length);
            int n;
            using (var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                var delayTask = Task.Delay(Timeout.Infinite, delayCts.Token);
                var completed = await Task.WhenAny(readTask, delayTask).ConfigureAwait(false);
                delayCts.Cancel();
                if (!ReferenceEquals(completed, readTask))
                {
                    throw new OperationCanceledException(cancellationToken);
                }
            }

            n = await readTask.ConfigureAwait(false);
#else
            var n = await reader.ReadAsync(buf.AsMemory(0, buf.Length), cancellationToken).ConfigureAwait(false);
#endif
            if (n == 0)
            {
                return sb.Length == 0 ? null : sb.ToString();
            }

            for (var i = 0; i < n; i++)
            {
                var ch = buf[i];
                if (ch == '\n')
                {
                    if (sb.Length > 0 && sb[^1] == '\r')
                    {
                        sb.Length--;
                    }

                    return sb.ToString();
                }

                sb.Append(ch);
                if (sb.Length > maxChars)
                {
                    throw new InvalidDataException($"Pipe request line exceeded maximum length of {maxChars} characters.");
                }
            }
        }
    }
}
