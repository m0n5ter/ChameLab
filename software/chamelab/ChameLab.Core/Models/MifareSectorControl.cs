using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Protocol;

namespace ChameLab.Models;

/// <summary>
/// Manages the sector queue and per-sector cancellation for one recovery/search operation,
/// independently of its global Stop token. Skipping a sector cancels its current attempt
/// and moves it to the end of the queue until all sectors are processed or stopped.
/// </summary>
public sealed class MifareSectorControl
{
    private readonly object _gate = new();
    private readonly List<int> _order = [];
    private readonly List<Pass> _passes = [];
    private readonly List<Scope> _active = [];
    private readonly HashSet<int> _deferred = [];
    private int _skipVersion;
    public event Action? Changed;

    public int CurrentSector
    {
        get { lock (_gate) return CurrentSectorLocked(); }
    }

    public bool HasActiveQueueOrSector
    {
        get
        {
            lock (_gate)
                return CurrentSectorLocked() >= 0 || (_passes.Count > 0 && _passes[^1].Remaining.Count > 0);
        }
    }

    public bool CanSkipCurrent
    {
        get
        {
            lock (_gate)
            {
                var current = CurrentSectorLocked();
                if (current < 0 || _passes.Count == 0) return false;
                var remaining = _passes[^1].Remaining;
                return remaining.Count > 1 && remaining.Contains(current);
            }
        }
    }

    internal int SkipVersion
    {
        get { lock (_gate) return _skipVersion; }
    }

    public bool IsDeferred(int sector)
    {
        lock (_gate) return _deferred.Contains(sector);
    }

    public int SkipCurrent()
    {
        int sector;
        lock (_gate)
        {
            sector = CurrentSectorLocked();
            if (sector < 0 || _passes.Count == 0) return -1;
            var currentPass = _passes[^1];
            if (currentPass.Remaining.Count <= 1 || !currentPass.Remaining.Contains(sector)) return -1;

            _order.Remove(sector);
            _order.Add(sector);
            foreach (var pass in _passes)
            {
                if (pass.Remaining.Remove(sector))
                {
                    pass.Remaining.Add(sector);
                    pass.IncrementDefer(sector);
                }
            }
            _deferred.Add(sector);
            _skipVersion++;
            foreach (var scope in _active)
            {
                if (scope.Sector == sector)
                {
                    scope.Canceled = true;
                    scope.Cancellation?.Cancel();
                }
            }
        }
        Changed?.Invoke();
        return sector;
    }

    internal void SeedOrder(IEnumerable<int> sectors)
    {
        lock (_gate)
        {
            foreach (var s in sectors)
                if (!_order.Contains(s)) _order.Add(s);
        }
    }

    internal Pass EnterPass(IEnumerable<int> sectors)
    {
        Pass pass;
        lock (_gate)
        {
            var unique = sectors.Distinct().ToList();
            foreach (var s in unique)
                if (!_order.Contains(s)) _order.Add(s);
            var set = unique.ToHashSet();
            var ordered = _order.Where(set.Contains).ToList();
            pass = new Pass(this, ordered);
            _passes.Add(pass);
        }
        Changed?.Invoke();
        return pass;
    }

    internal int[] OrderSectors(IEnumerable<int> sectors)
    {
        lock (_gate)
        {
            var list = sectors.Distinct().ToList();
            foreach (var s in list)
                if (!_order.Contains(s)) _order.Add(s);
            var set = list.ToHashSet();
            return _order.Where(set.Contains).ToArray();
        }
    }

    internal IReadOnlyList<(int Sector, MfKeyType Type)> OrderPairs(IEnumerable<(int Sector, MfKeyType Type)> pairs)
    {
        var list = pairs.ToList();
        if (list.Count <= 1) return list;
        lock (_gate)
        {
            foreach (var p in list)
                if (!_order.Contains(p.Sector)) _order.Add(p.Sector);
            var index = new Dictionary<int, int>(_order.Count);
            for (var i = 0; i < _order.Count; i++) index[_order[i]] = i;
            return list.OrderBy(p => index[p.Sector]).ToArray();
        }
    }

    /// <summary>Batch commands cannot be interrupted; their next request moves skipped sectors to the end.</summary>
    internal Scope Watch(int sector) => Enter(sector, null);

    internal async Task<bool> RunAsync(int sector, CancellationToken ct, Func<CancellationToken, Task> operation)
    {
        ct.ThrowIfCancellationRequested();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var scope = Enter(sector, cancellation);
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            await operation(cancellation.Token);
            return !scope.Canceled;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && scope.Canceled) { return false; }
    }

    private int CurrentSectorLocked() =>
        _active.Count > 0 && !_active[^1].Canceled ? _active[^1].Sector : -1;

    private Scope Enter(int sector, CancellationTokenSource? cancellation)
    {
        var scope = new Scope(this, sector, cancellation);
        lock (_gate)
        {
            if (!_active.Any(s => s.Sector == sector && s.Canceled))
                _deferred.Remove(sector);
            _active.Add(scope);
        }
        Changed?.Invoke();
        return scope;
    }

    internal sealed class Pass(MifareSectorControl owner, List<int> remaining) : IDisposable
    {
        private readonly Dictionary<int, int> _deferCounts = [];
        internal List<int> Remaining { get; } = remaining;

        public int RemainingCount
        {
            get { lock (owner._gate) return Remaining.Count; }
        }

        public bool TryNext(out int sector)
        {
            lock (owner._gate)
            {
                if (Remaining.Count == 0) { sector = -1; return false; }
                sector = Remaining[0];
                return true;
            }
        }

        public int[] Snapshot()
        {
            lock (owner._gate) return Remaining.ToArray();
        }

        public int DeferCount(int sector)
        {
            lock (owner._gate) return _deferCounts.GetValueOrDefault(sector);
        }

        internal void IncrementDefer(int sector) =>
            _deferCounts[sector] = _deferCounts.GetValueOrDefault(sector) + 1;

        public void Complete(int sector)
        {
            bool removed;
            lock (owner._gate) removed = Remaining.Remove(sector);
            if (removed) owner.Changed?.Invoke();
        }

        public void CompleteWhere(Func<int, bool> predicate)
        {
            bool removed;
            lock (owner._gate) removed = Remaining.RemoveAll(s => predicate(s)) > 0;
            if (removed) owner.Changed?.Invoke();
        }

        public void Dispose()
        {
            lock (owner._gate) owner._passes.Remove(this);
            owner.Changed?.Invoke();
        }
    }

    internal sealed class Scope(MifareSectorControl owner, int sector, CancellationTokenSource? cancellation) : IDisposable
    {
        internal int Sector => sector;
        internal CancellationTokenSource? Cancellation => cancellation;
        internal bool Canceled { get; set; }
        public void Dispose()
        {
            lock (owner._gate) owner._active.Remove(this);
            owner.Changed?.Invoke();
        }
    }
}
