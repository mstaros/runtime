// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

public static partial class CheckpointProof
{
    private static class ContextProof
    {
        private static readonly Func<ExecutionContext?, Action<object, object?, bool>, Action<FieldInfo, object?>, (string Culture, string UICulture, bool FlowSuppressed)> ContextValues =
            Helpers.GetMethod("GetCheckpointContextValues", BindingFlags.Static | BindingFlags.NonPublic)!
                .CreateDelegate<Func<ExecutionContext?, Action<object, object?, bool>, Action<FieldInfo, object?>, (string, string, bool)>>();
        private static readonly Func<object, FieldInfo?> LocateSlot = Helpers.GetMethod("FindCheckpointAsyncLocalField",
            BindingFlags.Static | BindingFlags.NonPublic)!.CreateDelegate<Func<object, FieldInfo?>>();
        private static readonly Func<Action?, FieldInfo[], object?[], TaskCompletionSource<Exception>, bool, ExecutionContext> BuildContext =
            Helpers.GetMethod("BuildCheckpointContext", BindingFlags.Static | BindingFlags.NonPublic)!
                .CreateDelegate<Func<Action?, FieldInfo[], object?[], TaskCompletionSource<Exception>, bool, ExecutionContext>>();

        private static readonly AsyncLocal<string?> ExplicitNull = new(), Omitted = new(), HostSlot = new();
        private static readonly AsyncLocal<string?> Dropped = new(change =>
        {
            if (!change.ThreadContextChanged) { Interlocked.Increment(ref s_droppedWrites); return; }
            if (change.PreviousValue == "worker secret" && change.CurrentValue == null) Interlocked.Increment(ref s_passiveClears);
            if (change.PreviousValue == null && change.CurrentValue == "worker secret") Interlocked.Increment(ref s_passiveReturns);
        });
        private static readonly AsyncLocal<string?> SwitchSlot = new(change =>
        {
            if (!change.ThreadContextChanged || change.CurrentValue != "frame") return;
            Interlocked.Increment(ref s_switches);
            if (s_readInNotification) GC.KeepAlive(Dropped.Value);
        });
        private static readonly AsyncLocal<string?> FollowingSlot = new(change =>
        {
            if (change.ThreadContextChanged && change.CurrentValue == "frame") Interlocked.Increment(ref s_following);
        });
        [ThreadStatic] private static AsyncLocal<string?>? t_unnamed;
        private static int s_ownerStarts, s_savedStarts, s_droppedWrites, s_switches, s_following, s_passiveClears, s_passiveReturns;
        private static bool s_readInNotification, s_readAfterWait;
        private static readonly ManualResetEventSlim SlotPublished = new(), FinishInitializer = new();
        private static ExecutionContext? s_initializingContext;

        private static class InitializingHolder
        {
            internal static readonly AsyncLocal<string?> Key = new();
            static InitializingHolder()
            {
                Key.Value = "initializing";
                // The observer obtains the actual local from the captured context without reading this type's fields.
                s_initializingContext = ExecutionContext.Capture();
                SlotPublished.Set();
                if (!FinishInitializer.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Slot lookup waited for the initializer.");
            }
        }

        private static class SavedHolder
        {
            internal static readonly AsyncLocal<string?> Text = new();
            static SavedHolder() => Interlocked.Increment(ref s_savedStarts);
        }

        private static class ContextOwner
        {
            internal static readonly AsyncLocal<string?> OwnerSlot = new();
            static ContextOwner()
            {
                Interlocked.Increment(ref s_ownerStarts);
                OwnerSlot.Value = HostSlot.Value;
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static async Task<int> Run(ValueTask<int> gate)
            {
                Prefix("context");
                Dropped.Value = "producer-only";
                SavedHolder.Text.Value = "original";
                ExplicitNull.Value = null;
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("he-IL");
                int result = await gate;
                if (s_readAfterWait) GC.KeepAlive(Dropped.Value);
                Require(OwnerSlot.Value == "frame" && HostSlot.Value == "frame", "Initializer writes did not flow in the restored frame.");
                Require(SavedHolder.Text.Value == "original", "The handler-free string did not survive the wait.");
                Require(ExplicitNull.Value == null && Omitted.Value == null, "A worker value leaked into the run.");
                Require(CultureInfo.CurrentCulture.Name == "fr-FR" && CultureInfo.CurrentUICulture.Name == "he-IL", "Frame cultures differ.");
                return result + 1;
            }
        }

        private static FieldInfo ContextField(string name) => typeof(ContextProof).GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!;
        private static MethodInfo ContextMethod() => typeof(ContextOwner).GetMethod(nameof(ContextOwner.Run), BindingFlags.Static | BindingFlags.NonPublic)!;
        private static TaskCompletionSource<Exception> ContextFailure() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        private static void CheckSlotLookup()
        {
            Exception? error = null;
            var thread = new Thread(() =>
            {
                try { RuntimeHelpers.RunClassConstructor(typeof(InitializingHolder).TypeHandle); }
                catch (Exception ex) { error = ex; }
            });
            thread.Start();
            try
            {
                Require(SlotPublished.Wait(TimeSpan.FromSeconds(10)), "Initializer did not publish its slot.");
                object? key = null;
                ContextValues(s_initializingContext, (local, value, _) => { if (Equals(value, "initializing")) key = local; },
                    (_, _) => throw new Exception("Unexpected saved field."));
                Require(key != null, "The initializer assignment was absent.");
                var field = LocateSlot(key!);
                Require(field?.DeclaringType == typeof(InitializingHolder) && field.Name == nameof(InitializingHolder.Key),
                    "Could not name a slot while its precise initializer was running.");
                Require(s_ownerStarts == 0, "Field lookup started an untouched initializer.");
            }
            finally { FinishInitializer.Set(); }
            Require(thread.Join(TimeSpan.FromSeconds(10)) && error == null, "Initializer did not finish successfully: " + error);

            t_unnamed = new AsyncLocal<string?>();
            t_unnamed.Value = "host value";
            bool visited = false;
            ContextValues(ExecutionContext.Capture(), (local, value, _) =>
            {
                if (ReferenceEquals(local, t_unnamed)) visited = Equals(value, "host value");
            }, (_, _) => { });
            Require(visited && LocateSlot(t_unnamed) == null, "A thread-static holder must be supplied by host identity.");
            var ordinary = new AsyncLocal<object?>();
            object token = new();
            ordinary.Value = token;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100_000; i++) ordinary.Value = ordinary.Value;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Require(ReferenceEquals(ordinary.Value, token) && allocated == 0, "Ordinary read and same-value write allocated " + allocated + " bytes.");
            Console.WriteLine("PASS running/cold static initializers, thread-static host identity, and allocation-free ordinary reads and same-value writes");
        }

        internal static void ProduceExecutionContext(string path)
        {
            ExecutionContext.Run(ExecutionContext.Capture()!, _ => CheckSlotLookup(), null);
            HostSlot.Value = "frame";
            var pending = ContextOwner.Run(new ValueTask<int>(new PendingSource(), 0));
            var methods = new[] { ContextMethod() };
            var capture = Helpers.GetMethod("CaptureCheckpoint", BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(typeof(int));
            var rows = new List<string>();
            object Encode(object value)
            {
                Require(value is ExecutionContext && rows.Count == 0, "Unexpected binding: " + value.GetType());
                bool host = false;
                var cultures = ContextValues((ExecutionContext)value, (local, contents, hasHandler) =>
                {
                    if (ReferenceEquals(local, HostSlot)) { host = Equals(contents, "frame"); return; }
                    if (contents == null) return;
                    var field = LocateSlot(local) ?? throw new Exception("Unnamed producer slot: " + local.GetType());
                    string name = field.DeclaringType!.FullName + "|" + field.Name;
                    rows.Add(hasHandler ? "drop|" + name : "saved|" + name + "|" + (string)contents);
                }, (_, _) => throw new Exception("Unexpected previously attached field."));
                Require(host, "Host identity or value missing at capture.");
                rows.Insert(0, cultures.Culture + "|" + cultures.UICulture);
                return "context";
            }
            var records = (object[][])capture.Invoke(null, new object?[] { pending, methods, (Func<object, object>)Encode, null })!;
            var f = records.Single();
            Require(Equals(f[4], "context") && rows.Count == 4 && rows[0] == "fr-FR|he-IL"
                && rows.Contains("saved|" + typeof(SavedHolder).FullName + "|" + nameof(SavedHolder.Text) + "|original")
                && rows.Contains("drop|" + typeof(ContextProof).FullName + "|" + nameof(Dropped))
                && rows.Contains("saved|" + typeof(ContextOwner).FullName + "|" + nameof(ContextOwner.OwnerSlot) + "|frame"),
                "Unexpected captured assignments: " + string.Join(", ", rows));
            Require(!pending.IsCompleted && ContextOwner.Run(new ValueTask<int>(41)).GetAwaiter().GetResult() == 42,
                "The uninterrupted continuation changed.");
            File.WriteAllLines(path + ".context", rows);
            Write(path, new[] { new[] { f[0], f[1], f[2], f[3], f[5], f[6] } });
            Console.WriteLine("PASS original run, both cultures, host binding, saved string, dropped handler slot and omitted null");
        }

        private static void RequireDropped(Action read)
        {
            try { read(); }
            catch (InvalidOperationException error) when (error.Message.Contains(typeof(ContextProof).FullName + "." + nameof(Dropped) + ": value was set before a durable wait and was not restored", StringComparison.Ordinal))
            { return; }
            throw new Exception("Missing named dropped-read failure.");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async Task<int> WaitAgain(ValueTask<int> gate) => 1 + await gate;

        private static void CheckSecondWait(ExecutionContext context)
        {
            var method = typeof(ContextProof).GetMethod(nameof(WaitAgain), BindingFlags.NonPublic | BindingFlags.Static)!;
            var capture = Helpers.GetMethod("CaptureCheckpoint", BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(typeof(int));
            bool dropped = false, saved = false;
            object Encode(object binding)
            {
                ContextValues((ExecutionContext)binding, (_, _, _) => { }, (field, value) =>
                {
                    dropped |= field == ContextField(nameof(Dropped)) && value == null;
                    saved |= field.DeclaringType == typeof(SavedHolder) && Equals(value, "original");
                });
                return "context";
            }
            ExecutionContext.Run(context, _ =>
            {
                using (ExecutionContext.SuppressFlow())
                    RequireDropped(() => GC.KeepAlive(Dropped.Value));
                var parked = WaitAgain(new ValueTask<int>(new PendingSource(), 0));
                capture.Invoke(null, new object?[] { parked, new[] { method }, (Func<object, object>)Encode, null });
                Require(!parked.IsCompleted && dropped && saved && s_savedStarts == 0,
                    "A second wait lost a named value or ran its holder's initializer.");
            }, null);
        }

        private static void CheckCopiedContext()
        {
            var suppressed = BuildContext(null, Array.Empty<FieldInfo>(), Array.Empty<object?>(), ContextFailure(), true);
            var description = ContextValues(suppressed, (_, _, _) => throw new Exception("Suppressed flow had an assignment."),
                (_, _) => throw new Exception("Suppressed flow had a named field."));
            Require(description.FlowSuppressed && !ContextValues(null, (_, _, _) => { }, (_, _) => { }).FlowSuppressed,
                "Suppressed flow and the ordinary default context must remain distinct.");
            var drop = ContextField(nameof(Dropped));
            var failure = ContextFailure();
            var context = BuildContext(static () => { }, new[] { drop }, new object?[] { null }, failure, false);
            var mapField = typeof(ExecutionContext).GetField("m_localValues", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var checkpointMapType = mapField.GetValue(context)!.GetType();
            ExecutionContext.Run(context, _ =>
            {
                // Creating and clearing the last real value used to collapse the context to the default.
                var temporary = new AsyncLocal<string?>();
                temporary.Value = "last";
                temporary.Value = null;
                var sibling = ExecutionContext.Capture()!.CreateCopy();
                bool named = false;
                ContextValues(sibling, (_, _, _) => { }, (field, value) => named |= field == drop && value == null);
                Require(named, "A second capture lost the dropped name.");
                RequireDropped(() => GC.KeepAlive(Dropped.Value));
                using (ExecutionContext.SuppressFlow())
                    RequireDropped(() => GC.KeepAlive(Dropped.Value));
                RequireDropped(() => GC.KeepAlive(Dropped.Value));
                int writes = s_droppedWrites;
                Dropped.Value = null;
                Require(s_droppedWrites == writes, "A null overwrite of a dropped value fired an assignment notification.");
                Require(!checkpointMapType.IsInstanceOfType(mapField.GetValue(ExecutionContext.Capture()!)),
                    "Removing the final name kept the checkpoint map.");
                bool assignedNull = false;
                ContextValues(ExecutionContext.Capture(), (key, value, _) => assignedNull |= ReferenceEquals(key, Dropped) && value == null,
                    (_, _) => throw new Exception("Writing null kept the dropped name."));
                Require(Dropped.Value == null && assignedNull, "Writing null did not clear the dropped name.");
                ExecutionContext.Run(sibling, _ =>
                {
                    RequireDropped(() => GC.KeepAlive(Dropped.Value));
                    Dropped.Value = "new";
                    Require(Dropped.Value == "new", "Writing a value did not clear the dropped name.");
                }, null);
                Require(Dropped.Value == null, "A sibling write leaked.");
            }, null);
            CheckReentrantNotification(context, failure);
            Console.WriteLine("PASS second capture, last value removed, sibling contexts, and null and non-null overwrites");
        }

        private static void CheckReentrantNotification(ExecutionContext restored, TaskCompletionSource<Exception> failure)
        {
            bool armed = true, inside = false, following = false;
            var first = new AsyncLocal<string?>(change =>
            {
                if (!armed || !change.ThreadContextChanged || change.CurrentValue == null) return;
                armed = false;
                inside = true;
                try { ExecutionContext.Run(restored, _ => GC.KeepAlive(Dropped.Value), null); }
                finally { inside = false; }
            });
            var second = new AsyncLocal<string?>(change =>
            {
                if (!inside && change.ThreadContextChanged && change.CurrentValue != null) following = true;
            });
            ExecutionContext? ordinary = null;
            ExecutionContext.Run(ExecutionContext.Capture()!, _ =>
            {
                first.Value = "ordinary";
                second.Value = "ordinary";
                ordinary = ExecutionContext.Capture();
            }, null);
            ExecutionContext.Run(ordinary!, _ => { }, null);
            Require(!armed && following && failure.Task.IsCompletedSuccessfully,
                "An ordinary notification that entered a restored context lost the failure or skipped a later handler.");
        }

        internal static void RestoreExecutionContext(string path, bool failFirst)
        {
            object[] frame = Read(path, out int producer).Single();
            Require(producer != Environment.ProcessId && s_ownerStarts == 0, "The restore must start in a fresh worker.");
            CheckCopiedContext();
            string[] rows = File.ReadAllLines(path + ".context");
            var cultures = rows[0].Split('|');
            var fields = new List<FieldInfo>();
            var values = new List<object?>();
            foreach (string row in rows.Skip(1))
            {
                var parts = row.Split('|');
                var type = typeof(ContextProof).Assembly.GetType(parts[1], throwOnError: true)!;
                var field = type.GetField(parts[2], BindingFlags.Static | BindingFlags.NonPublic)!;
                fields.Add(field);
                values.Add(parts[0] == "drop" ? null : parts[3]);
            }

            var records = new[] { new object[] { frame[0], frame[1], frame[2], frame[3], "context", frame[4], frame[5] } };
            var methods = new[] { ContextMethod() };
            var restore = Helpers.GetMethod("RestoreCheckpoint", BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(typeof(int));
            var completed = Task.FromResult(41);
            s_restoring = true;
            HostSlot.Value = "caller";
            Omitted.Value = ExplicitNull.Value = "worker";
            Dropped.Value = "worker secret";
            Task<int> Resume(TaskCompletionSource<Exception> failure)
            {
                bool cold = s_savedStarts == 0;
                var target = BuildContext(() =>
                {
                    HostSlot.Value = SwitchSlot.Value = FollowingSlot.Value = "frame";
                    CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultures[0]);
                    CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultures[1]);
                }, fields.ToArray(), values.ToArray(), failure, false);
                if (cold && !s_readInNotification)
                    CheckSecondWait(target);
                object Decode(object key) => Equals(key, "context") ? target : throw new Exception("Unexpected binding: " + key);
                return (Task<int>)restore.Invoke(null, new object?[] { records, methods, completed, true, (Func<object, object>)Decode, null })!;
            }

            if (failFirst)
            {
                var failure = ContextFailure();
                s_readInNotification = true;
                var failed = Resume(failure);
                RequireDropped(() => failed.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult());
                s_readInNotification = false;
                Require(failed.IsFaulted && failure.Task.IsCompletedSuccessfully
                    && ReferenceEquals(failed.Exception!.GetBaseException(), failure.Task.Result) && s_following > 0,
                    "The callback failure did not reach its own run or stopped the remaining notifications.");
            }
            var healthy = ContextFailure();
            int value = Resume(healthy).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            Require(value == 42 && !healthy.Task.IsCompleted && s_ownerStarts == 1 && s_prefixCalls == 0
                && s_switches > 0 && s_following > 0 && s_passiveClears > 0 && s_passiveReturns > 0
                && HostSlot.Value == "caller" && ContextOwner.OwnerSlot.Value == null
                && ExplicitNull.Value == "worker" && Omitted.Value == "worker" && Dropped.Value == "worker secret", "Restoration changed the run or the worker's ambient context.");
            if (!failFirst)
            {
                s_readAfterWait = true;
                var failed = Resume(ContextFailure());
                RequireDropped(() => failed.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult());
                Require(failed.IsFaulted, "A continued script read a dropped slot without faulting.");
                Console.WriteLine("PASS direct dropped read faults the restored script");
            }
            Console.WriteLine(failFirst ? "PASS named callback failure followed by a successful restore in the same worker"
                : "PASS fresh restore, passive notifications and precise initializer writes in the frame only");
        }
    }
}
