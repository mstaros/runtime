// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace System.Threading
{
    public sealed partial class ExecutionContext
    {
        private static ConditionalWeakTable<Exception, TaskCompletionSource<Exception>>? s_checkpointReadOwners;

        [ThreadStatic]
        private static (bool Active, Exception? Read) t_checkpointNotification;

        private ExecutionContext(IAsyncLocalValueMap values, IAsyncLocal[]? notifications, bool flowSuppressed,
            WeakReference<IAsyncLocal>[]? nullWrites, (FieldInfo Field, bool Dropped)[]? fields,
            TaskCompletionSource<Exception>? failure) : this(values, notifications, flowSuppressed)
        {
            m_checkpointNullWrites = nullWrites;
            m_checkpointFields = fields;
            m_checkpointNotificationFailure = failure;
        }

        private static WeakReference<IAsyncLocal>[] RememberCheckpointNull(WeakReference<IAsyncLocal>[]? previous, IAsyncLocal local)
        {
            if (previous == null)
                return [new WeakReference<IAsyncLocal>(local)];

            foreach (var weak in previous)
                if (weak.TryGetTarget(out var key) && ReferenceEquals(key, local))
                    return previous;

            var live = new List<WeakReference<IAsyncLocal>>(previous.Length + 1);
            foreach (var weak in previous)
                if (weak.TryGetTarget(out _))
                    live.Add(weak);
            live.Add(new WeakReference<IAsyncLocal>(local));
            return live.ToArray();
        }

        private static (FieldInfo Field, bool Dropped)[]? RemoveCheckpointFields(
            (FieldInfo Field, bool Dropped)[] fields, IAsyncLocal local)
        {
            List<(FieldInfo Field, bool Dropped)>? keep = null;
            for (int i = 0; i < fields.Length; i++)
            {
                if (ReferenceEquals(AsyncHelpers.ReadCheckpointStaticReference(fields[i].Field), local))
                {
                    if (keep == null)
                    {
                        keep = new(fields.Length - 1);
                        for (int j = 0; j < i; j++)
                            keep.Add(fields[j]);
                    }
                }
                else
                {
                    keep?.Add(fields[i]);
                }
            }
            return keep == null ? fields : keep.Count == 0 ? null : keep.ToArray();
        }

        private bool TryReadCheckpointField(IAsyncLocal local)
        {
            foreach (var (field, dropped) in m_checkpointFields!)
            {
                if (!ReferenceEquals(AsyncHelpers.ReadCheckpointStaticReference(field), local))
                    continue;
                if (!dropped)
                    return true;

                var error = new InvalidOperationException(
                    $"{field.DeclaringType}.{field.Name}: value was set before a durable wait and was not restored.");
                LazyInitializer.EnsureInitialized(ref s_checkpointReadOwners).Add(error, m_checkpointNotificationFailure!);
                if (t_checkpointNotification.Active)
                    t_checkpointNotification.Read = error;
                throw error;
            }
            return false;
        }

        private static bool FindCheckpointRead(Exception? error, [NotNullWhen(true)] out Exception? read,
            [NotNullWhen(true)] out TaskCompletionSource<Exception>? owner)
        {
            var owners = Volatile.Read(ref s_checkpointReadOwners);
            while (error != null && owners != null)
            {
                if (owners.TryGetValue(error, out owner))
                {
                    read = error;
                    return true;
                }

                if (error is AggregateException aggregate)
                {
                    foreach (var inner in aggregate.InnerExceptions)
                        if (FindCheckpointRead(inner, out read, out owner))
                            return true;
                    break;
                }
                error = error.InnerException;
            }
            read = null;
            owner = null;
            return false;
        }

        private static void NotifyCheckpointContextChange(IAsyncLocal local, object? previous, object? current)
        {
            // A notification may read through package code, catch the diagnostic and throw a wrapper.
            // Keep a read scoped to this callback, including nested context switches.
            // Even a handler entered on an ordinary context can run code under a restored context.
            var outer = t_checkpointNotification;
            t_checkpointNotification = (true, null);
            try
            {
                local.OnValueChanged(previous, current, contextChanged: true);
            }
            catch (Exception ex) when (FindCheckpointRead(ex, out var read, out var owner) ||
                FindCheckpointRead(t_checkpointNotification.Read, out read, out owner))
            {
                owner.TrySetResult(read);
            }
            finally
            {
                t_checkpointNotification = outer;
            }
        }

        internal static bool TryReportCheckpointRead(Exception error)
        {
            if (!FindCheckpointRead(error, out var read, out var owner))
                return false;
            owner.TrySetResult(read);
            return true;
        }

        internal (string Culture, string UICulture) VisitCheckpointContext(
            Action<object, object?> visitValue, Action<FieldInfo, bool> visitField)
        {
            var cultures = CultureInfo.GetCheckpointCultureNames(m_localValues, out var cultureLocal, out var uiCultureLocal);
            HashSet<object>? namedKeys = null;
            if (m_checkpointFields != null)
            {
                foreach (var (field, dropped) in m_checkpointFields)
                {
                    visitField(field, dropped);
                    if (AsyncHelpers.ReadCheckpointStaticReference(field) is IAsyncLocal key)
                        (namedKeys ??= new(ReferenceEqualityComparer.Instance)).Add(key);
                }
            }
            void Visit(object key, object? value)
            {
                if (!ReferenceEquals(key, cultureLocal) && !ReferenceEquals(key, uiCultureLocal) && namedKeys?.Contains(key) != true)
                    visitValue(key, value);
            }
            m_localValues?.VisitCheckpointValues(Visit);
            if (m_checkpointNullWrites != null)
            {
                foreach (var weak in m_checkpointNullWrites)
                    if (weak.TryGetTarget(out var key) && m_localValues?.TryGetValue(key, out _) != true)
                        Visit(key, null);
            }
            return cultures;
        }

        internal ExecutionContext WithCheckpointFields(FieldInfo[] nullFields, FieldInfo[] droppedFields,
            TaskCompletionSource<Exception> failure)
        {
            if (nullFields.Length == 0 && droppedFields.Length == 0 && m_checkpointFields == null)
                return this;

            var fields = new (FieldInfo Field, bool Dropped)[checked(nullFields.Length + droppedFields.Length)];
            var seen = new HashSet<FieldInfo>();
            IAsyncLocalValueMap values = m_localValues ?? AsyncLocalValueMap.Empty;
            IAsyncLocal[]? notifications = m_localChangeNotifications;
            for (int i = 0; i < fields.Length; i++)
            {
                bool dropped = i >= nullFields.Length;
                FieldInfo field = dropped ? droppedFields[i - nullFields.Length] : nullFields[i];
                if (!AsyncHelpers.IsCheckpointAsyncLocalField(field) || !seen.Add(field))
                    throw new ArgumentException("Expected a distinct static field that can hold an AsyncLocal.");

                fields[i] = (field, dropped);
                if (AsyncHelpers.ReadCheckpointStaticReference(field) is IAsyncLocal key && values.TryGetValue(key, out _))
                {
                    // The fresh worker may already use this slot. Remove its value before notifications compare maps.
                    values = values.Set(key, null, treatNullValueAsNonexistent: true);
                    if (notifications != null && Array.IndexOf(notifications, key) >= 0)
                    {
                        var remaining = Array.FindAll(notifications, item => !ReferenceEquals(item, key));
                        notifications = remaining.Length == 0 ? null : remaining;
                    }
                }
            }
            if (fields.Length == 0 && m_checkpointNullWrites == null && AsyncLocalValueMap.IsEmpty(values))
                return m_isFlowSuppressed ? DefaultFlowSuppressed : Default;
            return new ExecutionContext(values, notifications, m_isFlowSuppressed, m_checkpointNullWrites,
                fields.Length == 0 ? null : fields, droppedFields.Length == 0 ? null : failure);
        }
    }
}
