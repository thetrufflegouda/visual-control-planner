using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SharpGen.Runtime;

namespace VisualControlsBinder.Runtime;

internal sealed class RuntimeEngine : IDisposable
{
    private readonly RuntimeProfile profile;
    private readonly Dictionary<string, Guid> bindings;
    private readonly IRuntimeOutputSink sink;
    private readonly nint ownerWindow;
    private readonly object lifecycle = new();
    private readonly ConcurrentQueue<(string Slot, IReadOnlyDictionary<string, string> Replacements)> inputUpdates = new();
    private readonly ConcurrentQueue<(string Mode, Dictionary<RuntimeOutput, RuntimeOutput> Map, TaskCompletionSource<bool> Result)> axisUpdates = new();
    private Thread? worker;
    private ManualResetEventSlim? stop;
    private RuntimeSnapshot snapshot = RuntimeSnapshot.Empty;
    private Exception? cleanupFailure;
    private volatile bool running;
    private bool disposed;

    public RuntimeEngine(RuntimeProfile profile, IReadOnlyDictionary<string, Guid> bindings,
        IRuntimeOutputSink sink, nint ownerWindow)
    {
        this.profile = profile;
        this.bindings = new Dictionary<string, Guid>(bindings, StringComparer.Ordinal);
        this.sink = sink;
        this.ownerWindow = ownerWindow;
    }

    public bool IsRunning => running;
    public RuntimeSnapshot Snapshot => Volatile.Read(ref snapshot);
    public bool ReadsDevice(Guid device) => bindings.ContainsValue(device);

    public void Start()
    {
        lock (lifecycle)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (running) return;
            Stop();
            var evaluator = new RuntimeEvaluator(profile);
            foreach (string slot in evaluator.SourceSlots)
                if (!bindings.TryGetValue(slot, out Guid device) || device == Guid.Empty)
                    throw new InvalidOperationException($"Pair a physical controller with {slot} before activating this plan.");
            if (bindings.Count > 0 && ownerWindow == 0)
                throw new InvalidOperationException("The VCP window must be available while the input plan is active.");

            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var request = new ManualResetEventSlim();
            stop = request;
            worker = new Thread(() => Run(evaluator, ready, request)) { IsBackground = true, Name = "VCP input runtime" };
            worker.Start();
            try
            {
                ready.Task.GetAwaiter().GetResult();
            }
            catch
            {
                JoinWorker();
                throw;
            }
        }
    }

    public void Stop()
    {
        lock (lifecycle)
        {
            if (JoinWorker() is { } failure)
                throw new InvalidOperationException(failure.Message, failure);
        }
    }

    public bool UpdatePhysicalInputs(string slot, Guid device, IReadOnlyDictionary<string, string> replacements)
    {
        lock (lifecycle)
        {
            if (!running || bindings.GetValueOrDefault(slot) != device)
                return false;
            if (replacements.Count > 0)
                inputUpdates.Enqueue((slot, replacements));
            return true;
        }
    }

    internal bool RetargetAxes(string mode, Dictionary<RuntimeOutput, RuntimeOutput> map)
    {
        lock (lifecycle)
        {
            if (!running || sink is not WindowsRuntimeOutputSink) return false;
            var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            axisUpdates.Enqueue((mode, map, result));
            if (!result.Task.Wait(500)) result.TrySetResult(false);
            return result.Task.Result;
        }
    }

    private Exception? JoinWorker()
    {
        stop?.Set();
        worker?.Join();
        inputUpdates.Clear();
        axisUpdates.Clear();
        stop?.Dispose();
        stop = null;
        worker = null;
        Exception? failure = cleanupFailure;
        cleanupFailure = null;
        return failure;
    }

    private void Run(RuntimeEvaluator evaluator, TaskCompletionSource ready, ManualResetEventSlim request)
    {
        var captures = new Dictionary<Guid, RuntimeDirectInput.Capture>();
        var inputs = new Dictionary<string, RuntimeJoystickState>(StringComparer.Ordinal);
        var required = evaluator.SourceSlots.ToHashSet(StringComparer.Ordinal);
        var changes = new List<RuntimeDirectInput.Capture.Change>(128);
        var disconnected = new List<Guid>();
        RuntimeDirectInput? reader = null;
        PythonWorker? python = null;
        Exception? fault = null;
        bool started = false;
        // Ask Windows for a 1 ms timer while pulses run, so the loop below wakes every few milliseconds.
        bool fineTiming = evaluator.NeedsFineTiming && timeBeginPeriod(1) == 0;
        try
        {
            if (evaluator.AllScripts.Any())
            {
                python = new PythonWorker();
                evaluator.StartScripts(python);
            }
            reader = bindings.Count == 0 ? null : new RuntimeDirectInput(ownerWindow);
            Connect(reader, captures, inputs, required, initial: true);
            evaluator.RequireSources(inputs);
            started = true;
            sink.Start(evaluator.VirtualDevices);
            evaluator.Step(inputs, sink, TimeSpan.Zero, TimeSpan.Zero);
            Publish(evaluator, inputs);
            running = true;
            ready.SetResult();

            var clock = Stopwatch.StartNew();
            TimeSpan lastFrame = TimeSpan.Zero;
            TimeSpan refreshAt = TimeSpan.Zero;
            TimeSpan reconnectAt = TimeSpan.Zero;
            while (!request.Wait(4))
            {
                while (inputUpdates.TryDequeue(out var update))
                    evaluator.UpdatePhysicalInputs(update.Slot, update.Replacements);
                while (axisUpdates.TryDequeue(out var changeAxes))
                {
                    if (changeAxes.Result.Task.IsCompleted) continue;
                    bool supported = sink is WindowsRuntimeOutputSink driver &&
                        changeAxes.Map.Values.All(axis => driver.HasAxis(axis.DeviceId, axis.Index));
                    changeAxes.Result.TrySetResult(supported && evaluator.RetargetAxes(changeAxes.Mode, changeAxes.Map));
                }
                TimeSpan now = clock.Elapsed;
                var frameLength = now - lastFrame;
                var elapsed = frameLength.TotalMilliseconds > 50 ? TimeSpan.FromMilliseconds(50) : frameLength;
                lastFrame = now;

                changes.Clear();
                disconnected.Clear();
                foreach (var (id, capture) in captures)
                    if (!capture.Poll(changes))
                        disconnected.Add(id);
                foreach (Guid id in disconnected)
                    Disconnect(id, captures, inputs);

                bool deviceDisconnected = disconnected.Count > 0;
                if (changes.Count == 0)
                {
                    evaluator.Step(inputs, sink, now, elapsed, deviceDisconnected);
                }
                else
                {
                    changes.Sort(RuntimeDirectInput.Capture.Change.Compare);
                    foreach (var change in changes)
                    {
                        change.Apply();
                        evaluator.Step(inputs, sink, now, elapsed, deviceDisconnected);
                        elapsed = TimeSpan.Zero;
                    }
                }

                if (now >= reconnectAt && inputs.Count < bindings.Count)
                {
                    Connect(reader, captures, inputs, required, initial: false);
                    reconnectAt = now + TimeSpan.FromMilliseconds(500);
                }
                if (now >= refreshAt)
                {
                    Publish(evaluator, inputs);
                    refreshAt = now + TimeSpan.FromMilliseconds(75);
                }
            }
        }
        catch (Exception ex)
        {
            fault = ex;
        }
        finally
        {
            if (started)
            {
                try { sink.Stop(); }
                catch (Exception ex) { cleanupFailure = ex; }
            }
            python?.Dispose();
            foreach (var capture in captures.Values)
            {
                try { capture.Dispose(); }
                catch (Exception ex) { fault = Combine(fault, ex); }
            }
            if (reader is not null)
            {
                try { reader.Dispose(); }
                catch (Exception ex) { fault = Combine(fault, ex); }
            }
            if (cleanupFailure is { } releaseError)
                fault = Combine(fault, releaseError);
            if (fault is not null)
            {
                Volatile.Write(ref snapshot, RuntimeSnapshot.Empty with { Mode = evaluator.ActiveMode, Error = fault.Message });
                ready.TrySetException(fault);
            }
            else
            {
                Volatile.Write(ref snapshot, RuntimeSnapshot.Empty with { Mode = evaluator.ActiveMode });
            }
            if (fineTiming)
                timeEndPeriod(1);
            running = false;
        }
    }

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint period);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint period);

    private static Exception Combine(Exception? previous, Exception current) =>
        previous is null ? current : new InvalidOperationException($"{previous.Message} Cleanup also failed: {current.Message}", previous);

    private void Connect(RuntimeDirectInput? reader, Dictionary<Guid, RuntimeDirectInput.Capture> captures,
        Dictionary<string, RuntimeJoystickState> inputs, HashSet<string> required, bool initial)
    {
        if (reader is null) return;
        foreach (var (slot, id) in bindings)
        {
            if (id == Guid.Empty || inputs.ContainsKey(slot)) continue;
            try
            {
                if (!captures.TryGetValue(id, out var capture))
                {
                    capture = reader.Open(id);
                    captures.Add(id, capture);
                }
                inputs.Add(slot, capture.State);
            }
            catch (Exception ex) when (ex is SharpGenException or InvalidOperationException)
            {
                if (initial && required.Contains(slot))
                    throw new InvalidOperationException($"VCP could not read the physical controller for {slot}. Check the connection and HidHide access.", ex);
            }
        }
    }

    private void Disconnect(Guid id, Dictionary<Guid, RuntimeDirectInput.Capture> captures,
        Dictionary<string, RuntimeJoystickState> inputs)
    {
        if (captures.Remove(id, out var capture))
            capture.Dispose();
        foreach (var (slot, binding) in bindings)
            if (binding == id)
                inputs.Remove(slot);
    }

    private void Publish(RuntimeEvaluator evaluator, Dictionary<string, RuntimeJoystickState> inputs) =>
        Volatile.Write(ref snapshot, evaluator.Snapshot(inputs, bindings.Keys.Where(slot => !inputs.ContainsKey(slot)).ToArray()));

    public void Dispose()
    {
        lock (lifecycle)
        {
            if (disposed) return;
            disposed = true;
            Exception? failure = JoinWorker();
            try { sink.Dispose(); }
            catch (Exception ex) { failure = Combine(failure, ex); }
            if (failure is not null)
                throw new InvalidOperationException(failure.Message, failure);
        }
    }
}
