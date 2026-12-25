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

        internal TaskCompletionSource<Exception>? CheckpointNotificationFailure =>
            (m_localValues as CheckpointAsyncLocalValueMap)?.Failure;

        internal sealed class CheckpointAsyncLocalValueMap : IAsyncLocalValueMap
        {
            private readonly IAsyncLocalValueMap _inner;
            // A null value denotes a dropped name. A saved value whose holder was cold at
            // restore is matched by name until overwritten. Notifications see only the inner map.
            private readonly (FieldInfo Field, object? Value)[] _names;
            internal TaskCompletionSource<Exception> Failure { get; }

            internal CheckpointAsyncLocalValueMap(IAsyncLocalValueMap inner,
                (FieldInfo Field, object? Value)[] names, TaskCompletionSource<Exception> failure)
            {
                System.Diagnostics.Debug.Assert(names.Length != 0);
                _inner = inner;
                _names = names;
                Failure = failure;
            }

            public bool TryGetValue(IAsyncLocal key, out object? value) => _inner.TryGetValue(key, out value);

            public void VisitCheckpointValues(Action<object, object?> visit) => _inner.VisitCheckpointValues(visit);

            internal void VisitNames(Action<FieldInfo, object?> visit)
            {
                foreach (var (field, value) in _names)
                {
                    if (AsyncHelpers.ReadCheckpointStaticReference(field) is IAsyncLocal key)
                    {
                        if (_inner.TryGetValue(key, out _))
                            continue;
                        visit(field, key.HasCheckpointChangeHandler ? null : value);
                    }
                    else
                    {
                        visit(field, value);
                    }
                }
            }

            private int FindName(IAsyncLocal key)
            {
                for (int i = 0; i < _names.Length; i++)
                    if (ReferenceEquals(AsyncHelpers.ReadCheckpointStaticReference(_names[i].Field), key))
                        return i;
                return -1;
            }

            internal bool HasName(IAsyncLocal key) => FindName(key) >= 0;

            internal object? ReadNamedValue(IAsyncLocal key)
            {
                int index = FindName(key);
                if (index < 0)
                    return null;
                var (field, value) = _names[index];
                if (value != null && !key.HasCheckpointChangeHandler)
                    return value;

                var error = new InvalidOperationException(
                    $"{field.DeclaringType}.{field.Name}: value was set before a durable wait and was not restored.");
                LazyInitializer.EnsureInitialized(ref s_checkpointReadOwners).Add(error, Failure);
                if (t_checkpointNotification.Active)
                    t_checkpointNotification.Read = error;
                throw error;
            }

            public IAsyncLocalValueMap Set(IAsyncLocal key, object? value, bool treatNullValueAsNonexistent)
            {
                var inner = _inner.Set(key, value, treatNullValueAsNonexistent);
                int first = FindName(key);
                if (first < 0)
                    return ReferenceEquals(inner, _inner) ? this : new CheckpointAsyncLocalValueMap(inner, _names, Failure);
                if (_names.Length == 1)
                    return inner;

                var remaining = new List<(FieldInfo Field, object? Value)>(_names.Length - 1);
                for (int i = 0; i < _names.Length; i++)
                    if (i < first || (i > first && !ReferenceEquals(AsyncHelpers.ReadCheckpointStaticReference(_names[i].Field), key)))
                        remaining.Add(_names[i]);
                return remaining.Count == 0 ? inner : new CheckpointAsyncLocalValueMap(inner, remaining.ToArray(), Failure);
            }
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
            Action<object, object?, bool> visitValue, Action<FieldInfo, object?> visitName)
        {
            var cultures = CultureInfo.GetCheckpointCultureNames(m_localValues, out var cultureLocal, out var uiCultureLocal);
            m_localValues?.VisitCheckpointValues((key, value) =>
            {
                if (!ReferenceEquals(key, cultureLocal) && !ReferenceEquals(key, uiCultureLocal))
                    visitValue(key, value, ((IAsyncLocal)key).HasCheckpointChangeHandler);
            });
            (m_localValues as CheckpointAsyncLocalValueMap)?.VisitNames(visitName);
            return cultures;
        }

        internal ExecutionContext WithCheckpointValues((FieldInfo Field, object? Value)[] entries,
            TaskCompletionSource<Exception> failure)
        {
            var initial = m_localValues ?? AsyncLocalValueMap.Empty;
            var inner = initial;
            List<(FieldInfo Field, object? Value)>? pending = null;
            foreach (var (field, value) in entries)
            {
                var key = AsyncHelpers.ReadCheckpointStaticReference(field) as IAsyncLocal;
                // The callback ran in an empty context. A value it installed is an explicit binding.
                if (key != null && initial.TryGetValue(key, out _))
                    continue;
                if (value != null && key != null && !key.HasCheckpointChangeHandler)
                {
                    inner = inner.Set(key, value, treatNullValueAsNonexistent: true);
                    continue;
                }
                (pending ??= new()).Add((field, key?.HasCheckpointChangeHandler == true ? null : value));
            }
            if (pending != null)
                inner = new CheckpointAsyncLocalValueMap(inner, pending.ToArray(), failure);
            return ReferenceEquals(inner, initial) ? this : new ExecutionContext(inner, m_localChangeNotifications, m_isFlowSuppressed);
        }
    }
}
