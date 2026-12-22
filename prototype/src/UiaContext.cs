// UiaContext.cs -- UI Automation "what is focused" probe (v0.9, phase 1).
//
// WHY: in password fields (and, in the "full" gating mode, in any non-editable
// control: buttons, lists, menus) KeyFlow must not buffer, convert or toggle
// anything.  UI Automation reports exactly that, but UIA is a cross-process COM
// API: a call can block for hundreds of milliseconds (or hang until the target
// application answers).  Therefore:
//   * UIA is only ever touched on a dedicated MTA worker thread;
//   * the caller gets a hard timeout (config uiaTimeoutMs, default 80 ms) and a
//     cheap "Available=false" fallback on any exception/timeout/hang;
//   * results are cached by (hwnd, time) for ~300 ms (CachedContextProbe), so the
//     polling timer asks UIA at most ~3 times per second;
//   * the keyboard hook itself never calls the probe: it reads a snapshot that
//     the polling timer publishes (see KeyboardPipeline.RefreshContextSnapshot).
//
// When UIA is unavailable (many applications return no usable tree at all, e.g.
// LibreOffice Writer gives 19 elements and 0 TextPattern) the probe reports
// Available=false and KeyFlow behaves exactly like 0.8.1.  This is the phase-1
// contract: no regression where UIA does not work.
//
// --selftest never calls the real probe: it uses IContextProbe test doubles.
using System;
using System.Diagnostics;
using System.Threading;
using System.Windows.Automation;

namespace KeyFlow
{
    /// <summary>What the focused UI element is, as far as conversion safety is concerned.
    /// All fields are set before the instance is published; readers never mutate it.</summary>
    public sealed class ContextInfo
    {
        /// <summary>True only when UIA answered within the timeout AND the focused element
        /// belongs to the probed window. False means "fall back to the 0.8.1 behavior".</summary>
        public bool Available;
        /// <summary>UIA Current.IsPassword: a password field must never be touched.</summary>
        public bool IsPassword;
        /// <summary>Focused control is Edit/Document/ComboBox with ValuePattern or TextPattern.</summary>
        public bool IsEditable;
        /// <summary>UIA control type name, e.g. "ControlType.Edit" (null when unavailable).</summary>
        public string ControlTypeName;
        /// <summary>UIA framework id, e.g. "Win32" / "WPF" (null when unavailable).</summary>
        public string FrameworkId;
        /// <summary>Human-readable reason; only used in log lines (never for gating).</summary>
        public string Reason;

        public static ContextInfo Unavailable(string reason)
        {
            ContextInfo c = new ContextInfo();
            c.Available = false;
            c.Reason = reason;
            return c;
        }

        /// <summary>Copy used by the cache so callers can never mutate a cached instance.</summary>
        public ContextInfo Clone()
        {
            ContextInfo c = new ContextInfo();
            c.Available = Available;
            c.IsPassword = IsPassword;
            c.IsEditable = IsEditable;
            c.ControlTypeName = ControlTypeName;
            c.FrameworkId = FrameworkId;
            c.Reason = Reason;
            return c;
        }
    }

    /// <summary>Abstract context probe; the real one uses UI Automation, --selftest uses fakes.</summary>
    public interface IContextProbe
    {
        /// <summary>Describe the focused control of <paramref name="hwnd"/>. Must not throw;
        /// return ContextInfo.Unavailable(...) instead.</summary>
        ContextInfo Get(IntPtr hwnd);
    }

    /// <summary>Always-unavailable probe: used when the config disables UIA or the real
    /// probe cannot even be constructed.</summary>
    public sealed class NullContextProbe : IContextProbe
    {
        public ContextInfo Get(IntPtr hwnd)
        {
            return ContextInfo.Unavailable("uia disabled");
        }
    }

    /// <summary>Small thread-safe (hwnd, time) cache in front of any probe: the polling
    /// timer may call every 100 ms, but the underlying probe (UIA) is only asked when
    /// the cached answer is older than ~300 ms or the window changed.</summary>
    public sealed class CachedContextProbe : IContextProbe, IDisposable
    {
        public const int DefaultTtlMs = 300;

        private readonly IContextProbe _inner;
        private readonly Func<long> _clock;
        private readonly long _ttlMs;
        private readonly object _sync = new object();
        private ContextInfo _cached;
        private IntPtr _cachedHwnd = IntPtr.Zero;
        private long _cachedAtMs;

        public CachedContextProbe(IContextProbe inner)
            : this(inner, null, DefaultTtlMs)
        {
        }

        public CachedContextProbe(IContextProbe inner, Func<long> clock, long ttlMs)
        {
            if (inner == null) throw new ArgumentNullException("inner");
            _inner = inner;
            _clock = clock != null ? clock : new Func<long>(SystemClock);
            _ttlMs = ttlMs > 0 ? ttlMs : DefaultTtlMs;
        }

        public int TtlMs { get { return (int)_ttlMs; } }

        private static long SystemClock()
        {
            // v0.15: monotonic milliseconds. Environment.TickCount is a 32-bit int that
            // wraps to negative after 24.9 days of uptime (Fast Startup makes that common).
            return MonotonicMs();
        }

        /// <summary>v0.15: monotonic millisecond clock (Stopwatch based, never wraps in practice).</summary>
        internal static long MonotonicMs()
        {
            return Stopwatch.GetTimestamp() * 1000L / Stopwatch.Frequency;
        }

        /// <summary>v0.15: release the wrapped probe (the UIA MTA worker thread) with the cache.</summary>
        public void Dispose()
        {
            IDisposable inner = _inner as IDisposable;
            if (inner != null)
            {
                try { inner.Dispose(); } catch { }
            }
        }

        public ContextInfo Get(IntPtr hwnd)
        {
            long now = _clock();
            lock (_sync)
            {
                if (_cached != null && (IntPtr)_cachedHwnd == hwnd)
                {
                    long age = now - _cachedAtMs;
                    if (age >= 0 && age < _ttlMs) return _cached.Clone();
                }
            }
            // The probe call is made OUTSIDE the lock: a slow UIA query must not block
            // anyone else (there is only the polling timer, but be safe).
            ContextInfo info = null;
            try { info = _inner.Get(hwnd); }
            catch (Exception ex) { info = ContextInfo.Unavailable("probe threw " + ex.GetType().Name); }
            if (info == null) info = ContextInfo.Unavailable("probe returned null");
            lock (_sync)
            {
                _cached = info.Clone();
                _cachedHwnd = hwnd;
                _cachedAtMs = _clock();
            }
            return info.Clone();
        }

        public void Invalidate()
        {
            lock (_sync)
            {
                _cached = null;
                _cachedHwnd = IntPtr.Zero;
                _cachedAtMs = 0;
            }
        }
    }

    /// <summary>Real UI Automation probe.
    ///
    /// The UIA calls run on a dedicated MTA worker thread (UIA client guidelines: the
    /// UI thread or a thread-pool thread without an apartment are bad ideas). The caller
    /// enqueues one request and waits at most TimeoutMs; on timeout the answer is
    /// Available=false and the worker result is simply picked up by a later request.
    /// A hung UIA call therefore costs the polling timer at most one timeout and never
    /// touches the keyboard hook.</summary>
    public sealed class Win32UiaContextProbe : IContextProbe, IDisposable
    {
        public const int DefaultTimeoutMs = 80;
        public const int MinTimeoutMs = 10;
        public const int MaxTimeoutMs = 1000;

        private readonly Func<int> _timeoutProvider;
        private readonly object _sync = new object();
        private readonly object _callSync = new object(); // serialise Get() callers
        private Thread _worker;
        private ManualResetEvent _request;
        private bool _disposed;
        private IntPtr _requestHwnd;
        private long _requestSeq;
        private long _doneSeq;
        private ContextInfo _result;

        public Win32UiaContextProbe()
            : this(new Func<int>(DefaultTimeout))
        {
        }

        public Win32UiaContextProbe(int timeoutMs)
            : this(MakeProvider(timeoutMs))
        {
        }

        /// <summary>Reads the timeout on every request, so a config change applies live.</summary>
        public Win32UiaContextProbe(Func<int> timeoutProvider)
        {
            _timeoutProvider = timeoutProvider != null ? timeoutProvider : new Func<int>(DefaultTimeout);
        }

        private static int DefaultTimeout()
        {
            return DefaultTimeoutMs;
        }

        private static Func<int> MakeProvider(int timeoutMs)
        {
            return delegate { return timeoutMs; };
        }

        public int TimeoutMs
        {
            get
            {
                int ms = 80;
                try { ms = _timeoutProvider(); }
                catch { ms = DefaultTimeoutMs; }
                return ClampTimeout(ms);
            }
        }

        public static int ClampTimeout(int ms)
        {
            if (ms < MinTimeoutMs) return MinTimeoutMs;
            if (ms > MaxTimeoutMs) return MaxTimeoutMs;
            return ms;
        }

        public bool Running
        {
            get { lock (_sync) return _worker != null && !_disposed; }
        }

        public ContextInfo Get(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return ContextInfo.Unavailable("no foreground window");
            lock (_callSync)
            {
                return GetCore(hwnd);
            }
        }

        private ContextInfo GetCore(IntPtr hwnd)
        {
            long seq;
            int timeout = TimeoutMs;
            lock (_sync)
            {
                if (_disposed) return ContextInfo.Unavailable("probe disposed");
                EnsureWorker();
                _requestHwnd = hwnd;
                seq = ++_requestSeq;
                _request.Set();
                long start = Stopwatch.GetTimestamp();
                while (_doneSeq < seq)
                {
                    double elapsedMs = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
                    int remaining = timeout - (int)elapsedMs;
                    if (remaining <= 0) return ContextInfo.Unavailable("timeout " + timeout + " ms");
                    if (!Monitor.Wait(_sync, remaining))
                        return ContextInfo.Unavailable("timeout " + timeout + " ms");
                }
                if (_result == null) return ContextInfo.Unavailable("no result");
                return _result;
            }
        }

        private void EnsureWorker()
        {
            if (_worker != null) return;
            _request = new ManualResetEvent(false);
            _worker = new Thread(new ThreadStart(WorkerLoop));
            _worker.IsBackground = true;
            _worker.Name = "KeyFlow-UIA";
            _worker.SetApartmentState(ApartmentState.MTA);
            _worker.Start();
        }

        private void WorkerLoop()
        {
            try
            {
                while (true)
                {
                    if (!_request.WaitOne()) continue;
                    IntPtr hwnd;
                    long seq;
                    lock (_sync)
                    {
                        if (_disposed) return;
                        hwnd = _requestHwnd;
                        seq = _requestSeq;
                        _request.Reset();
                    }
                    ContextInfo info = Query(hwnd);
                    lock (_sync)
                    {
                        _result = info;
                        _doneSeq = seq;
                        Monitor.PulseAll(_sync);
                    }
                }
            }
            catch (ObjectDisposedException)
            {
                // Dispose() closed the event while the worker was between requests.
            }
            catch (Exception ex)
            {
                Logger.Error("uia-worker", ex);
            }
        }

        /// <summary>Runs on the MTA worker thread only. Never throws.</summary>
        private static ContextInfo Query(IntPtr hwnd)
        {
            try
            {
                AutomationElement focused = AutomationElement.FocusedElement;
                if (focused == null) return ContextInfo.Unavailable("no focused element");
                if (!BelongsToWindow(focused, hwnd))
                    return ContextInfo.Unavailable("focused element is not in the probed window");
                ContextInfo info = new ContextInfo();
                info.Available = true;
                info.ControlTypeName = ControlTypeNameOf(focused);
                info.FrameworkId = FrameworkIdOf(focused);
                info.IsPassword = IsPasswordOf(focused);
                info.IsEditable = IsEditableElement(focused);
                return info;
            }
            catch (ElementNotAvailableException)
            {
                return ContextInfo.Unavailable("element not available");
            }
            catch (Exception ex)
            {
                return ContextInfo.Unavailable("uia exception " + ex.GetType().Name);
            }
        }

        /// <summary>Walk the raw UIA tree up to the outermost ControlType.Window node and
        /// require its NativeWindowHandle to be the window we were asked about. Anything
        /// else (no Window ancestor, different window, cross-process weirdness) is
        /// "unavailable" and keeps the pre-0.9 behavior.</summary>
        private static bool BelongsToWindow(AutomationElement focused, IntPtr hwnd)
        {
            try
            {
                AutomationElement node = focused;
                AutomationElement topWindow = null;
                for (int depth = 0; node != null && depth < 64; depth++)
                {
                    try
                    {
                        if (node.Current.ControlType == ControlType.Window) topWindow = node;
                    }
                    catch (ElementNotAvailableException)
                    {
                        break;
                    }
                    try
                    {
                        node = TreeWalker.RawViewWalker.GetParent(node);
                    }
                    catch
                    {
                        break;
                    }
                }
                if (topWindow == null) return false;
                object handle = topWindow.GetCurrentPropertyValue(AutomationElement.NativeWindowHandleProperty);
                if (handle is int) return (int)handle == hwnd.ToInt32();
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static string ControlTypeNameOf(AutomationElement element)
        {
            try { return element.Current.ControlType.ProgrammaticName; }
            catch { return null; }
        }

        private static string FrameworkIdOf(AutomationElement element)
        {
            try { return element.Current.FrameworkId; }
            catch { return null; }
        }

        private static bool IsPasswordOf(AutomationElement element)
        {
            try { return element.Current.IsPassword; }
            catch { return false; }
        }

        /// <summary>EditDocument/ComboBox with a usable ValuePattern or TextPattern.
        /// A read-only ValuePattern (e.g. a disabled edit box) is NOT editable.</summary>
        private static bool IsEditableElement(AutomationElement element)
        {
            ControlType type;
            try { type = element.Current.ControlType; }
            catch { return false; }
            if (type != ControlType.Edit && type != ControlType.Document && type != ControlType.ComboBox)
                return false;
            object pattern = null;
            try
            {
                if (element.TryGetCurrentPattern(ValuePattern.Pattern, out pattern) && pattern is ValuePattern)
                {
                    try
                    {
                        if (((ValuePattern)pattern).Current.IsReadOnly) return false;
                    }
                    catch { }
                    return true;
                }
            }
            catch { }
            try
            {
                if (element.TryGetCurrentPattern(TextPattern.Pattern, out pattern) && pattern is TextPattern)
                    return true;
            }
            catch { }
            return false;
        }

        public void Dispose()
        {
            Thread worker;
            ManualResetEvent request;
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                worker = _worker;
                request = _request;
                _request = null;
                if (request != null) { try { request.Set(); } catch { } }
            }
            if (worker != null)
            {
                try { worker.Join(200); } catch { }
            }
            if (request != null)
            {
                try { request.Close(); } catch { }
            }
        }
    }

    /// <summary>Factory for the probe the pipeline uses by default.</summary>
    public static class UiaContext
    {
        /// <summary>Cache lifetime: the polling timer refreshes every ~200 ms, UIA is asked
        /// at most every ~300 ms.</summary>
        public const int CacheTtlMs = CachedContextProbe.DefaultTtlMs;

        /// <summary>Build the production probe chain: UIA on MTA + hard timeout + cache.
        /// Never throws: on any construction problem a NullContextProbe is returned, which
        /// means "available=false" and therefore the exact pre-0.9 behavior.</summary>
        public static IContextProbe CreateDefaultProbe(AppConfig config)
        {
            try
            {
                Win32UiaContextProbe raw = new Win32UiaContextProbe(delegate
                {
                    return config == null ? Win32UiaContextProbe.DefaultTimeoutMs : config.UiaTimeoutMs;
                });
                return new CachedContextProbe(raw, null, CacheTtlMs);
            }
            catch (Exception ex)
            {
                Logger.Write("uia: probe construction failed, falling back to pre-0.9 behavior ("
                             + ex.GetType().Name + ": " + ex.Message + ")");
                return new NullContextProbe();
            }
        }
    }
}