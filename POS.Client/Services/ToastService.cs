using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using Microsoft.Data.Sqlite;

namespace POS.Client.Services;

public enum ToastType
{
    Success,
    Error,
    Warning,
    Info
}

public sealed class ToastMessage
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public ToastType Type { get; init; }
    public string Message { get; set; } = string.Empty;
    public string? Title { get; set; }
    public int DurationMs { get; init; }
    public string? DedupeKey { get; init; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public interface IToastService
{
    event Action? OnChange;
    IReadOnlyList<ToastMessage> Toasts { get; }

    Guid Show(ToastType type, string message, string? title = null, int? durationMs = null, string? dedupeKey = null);
    Guid Success(string message, string? title = null, int? durationMs = null, string? dedupeKey = null);
    Guid Error(string message, string? title = null, int? durationMs = null, string? dedupeKey = null);
    Guid Warning(string message, string? title = null, int? durationMs = null, string? dedupeKey = null);
    Guid Info(string message, string? title = null, int? durationMs = null, string? dedupeKey = null);
    Guid ErrorFromException(Exception ex, string fallbackMessage, string? title = null, string? dedupeKey = null);
    void Dismiss(Guid id);
    void Clear();
}

public sealed class ToastService : IToastService, IDisposable
{
    private const int MaxVisibleToasts = 5;
    private static readonly TimeSpan DuplicateSuppressionWindow = TimeSpan.FromMilliseconds(1500);

    private readonly object _lock = new();
    private readonly List<ToastMessage> _toasts = new();
    private readonly Dictionary<Guid, Timer> _timers = new();
    private bool _disposed;

    public event Action? OnChange;

    public IReadOnlyList<ToastMessage> Toasts
    {
        get
        {
            lock (_lock)
            {
                return _toasts.ToList();
            }
        }
    }

    public Guid Success(string message, string? title = null, int? durationMs = null, string? dedupeKey = null) =>
        Show(ToastType.Success, message, title, durationMs, dedupeKey);

    public Guid Error(string message, string? title = null, int? durationMs = null, string? dedupeKey = null) =>
        Show(ToastType.Error, message, title, durationMs, dedupeKey);

    public Guid Warning(string message, string? title = null, int? durationMs = null, string? dedupeKey = null) =>
        Show(ToastType.Warning, message, title, durationMs, dedupeKey);

    public Guid Info(string message, string? title = null, int? durationMs = null, string? dedupeKey = null) =>
        Show(ToastType.Info, message, title, durationMs, dedupeKey);

    public Guid ErrorFromException(Exception ex, string fallbackMessage, string? title = null, string? dedupeKey = null)
    {
        Debug.WriteLine($"[POS.Toast] {title ?? "Error"} | {fallbackMessage} | {ex}");
        string safeMessage = SanitizeExceptionMessage(ex, fallbackMessage);
        return Show(ToastType.Error, safeMessage, title ?? "Error", durationMs: null, dedupeKey: dedupeKey);
    }

    public Guid Show(ToastType type, string message, string? title = null, int? durationMs = null, string? dedupeKey = null)
    {
        if (string.IsNullOrWhiteSpace(message))
            return Guid.Empty;

        string cleanMessage = NormalizeMessage(message);
        string? cleanTitle = string.IsNullOrWhiteSpace(title) ? null : title.Trim();
        int effectiveDuration = durationMs ?? GetDefaultDurationMs(type);

        ToastMessage toast;
        lock (_lock)
        {
            if (_disposed) return Guid.Empty;

            var now = DateTime.UtcNow;

            if (!string.IsNullOrWhiteSpace(dedupeKey))
            {
                var existingByKey = _toasts.FirstOrDefault(t =>
                    string.Equals(t.DedupeKey, dedupeKey, StringComparison.OrdinalIgnoreCase));
                if (existingByKey != null)
                {
                    existingByKey.Message = cleanMessage;
                    existingByKey.Title = cleanTitle;
                    existingByKey.CreatedAtUtc = now;
                    ResetTimerLocked(existingByKey.Id, effectiveDuration);
                    toast = existingByKey;
                    goto Notify;
                }
            }

            var recentDuplicate = _toasts.FirstOrDefault(t =>
                t.Type == type &&
                string.Equals(t.Title, cleanTitle, StringComparison.Ordinal) &&
                string.Equals(t.Message, cleanMessage, StringComparison.Ordinal) &&
                (now - t.CreatedAtUtc) <= DuplicateSuppressionWindow);
            if (recentDuplicate != null)
            {
                recentDuplicate.CreatedAtUtc = now;
                ResetTimerLocked(recentDuplicate.Id, effectiveDuration);
                return recentDuplicate.Id;
            }

            while (_toasts.Count >= MaxVisibleToasts)
            {
                var oldest = _toasts[0];
                _toasts.RemoveAt(0);
                DisposeTimerLocked(oldest.Id);
            }

            toast = new ToastMessage
            {
                Id = Guid.NewGuid(),
                Type = type,
                Message = cleanMessage,
                Title = cleanTitle,
                DurationMs = effectiveDuration,
                DedupeKey = dedupeKey,
                CreatedAtUtc = now
            };

            _toasts.Add(toast);
            ResetTimerLocked(toast.Id, effectiveDuration);
        }

    Notify:
        NotifyChanged();
        return toast.Id;
    }

    public void Dismiss(Guid id)
    {
        bool removed = false;
        lock (_lock)
        {
            var idx = _toasts.FindIndex(t => t.Id == id);
            if (idx >= 0)
            {
                _toasts.RemoveAt(idx);
                removed = true;
            }
            DisposeTimerLocked(id);
        }

        if (removed)
        {
            NotifyChanged();
        }
    }

    public void Clear()
    {
        bool hadAny;
        lock (_lock)
        {
            hadAny = _toasts.Count > 0;
            _toasts.Clear();
            foreach (var timer in _timers.Values)
            {
                try { timer.Dispose(); } catch { }
            }
            _timers.Clear();
        }

        if (hadAny)
        {
            NotifyChanged();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _toasts.Clear();
            foreach (var timer in _timers.Values)
            {
                try { timer.Dispose(); } catch { }
            }
            _timers.Clear();
        }
    }

    private void ResetTimerLocked(Guid id, int durationMs)
    {
        DisposeTimerLocked(id);
        if (durationMs <= 0) return;

        var timer = new Timer(_ => Dismiss(id), null, durationMs, Timeout.Infinite);
        _timers[id] = timer;
    }

    private void DisposeTimerLocked(Guid id)
    {
        if (_timers.Remove(id, out var timer))
        {
            try { timer.Dispose(); } catch { }
        }
    }

    private void NotifyChanged()
    {
        var handlers = OnChange;
        if (handlers == null) return;

        foreach (var del in handlers.GetInvocationList())
        {
            try
            {
                ((Action)del).Invoke();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[POS.Toast] Listener error ignored: {ex.Message}");
            }
        }
    }

    private static int GetDefaultDurationMs(ToastType type) => type switch
    {
        ToastType.Success => 3500,
        ToastType.Info => 4000,
        ToastType.Warning => 5500,
        ToastType.Error => 6500,
        _ => 4000
    };

    private static string NormalizeMessage(string raw)
    {
        string trimmed = raw.Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (trimmed.Contains("  ", StringComparison.Ordinal))
        {
            trimmed = trimmed.Replace("  ", " ", StringComparison.Ordinal);
        }

        if (trimmed.Length > 320)
        {
            trimmed = trimmed[..317].TrimEnd() + "...";
        }
        return trimmed;
    }

    private static string SanitizeExceptionMessage(Exception ex, string fallbackMessage)
    {
        if (ex is HttpRequestException)
        {
            return $"{fallbackMessage} Unable to reach the server. Check your network connection.";
        }
        if (ex is TaskCanceledException or TimeoutException)
        {
            return $"{fallbackMessage} The request timed out. Please try again.";
        }
        if (ex is SqliteException)
        {
            return $"{fallbackMessage} A local storage error occurred.";
        }

        if (ex is InvalidOperationException or ArgumentException)
        {
            string msg = ex.Message?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(msg) &&
                msg.Length <= 240 &&
                !LooksTechnical(msg))
            {
                return msg;
            }
        }

        return fallbackMessage;
    }

    private static bool LooksTechnical(string msg) =>
        msg.Contains("   at ", StringComparison.Ordinal) ||
        msg.Contains("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) ||
        msg.Contains("<html", StringComparison.OrdinalIgnoreCase) ||
        msg.Contains("System.", StringComparison.Ordinal) ||
        msg.Contains("Microsoft.", StringComparison.Ordinal) ||
        msg.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) ||
        msg.Contains("SQLite Error", StringComparison.OrdinalIgnoreCase) ||
        msg.Contains("Exception:", StringComparison.Ordinal);
}
