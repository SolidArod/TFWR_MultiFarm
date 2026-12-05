using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace TFWR_MultiFarm
{
    public class SecondFarmManager : MonoBehaviour
    {
        public static SecondFarmManager Instance { get; private set; }

        public const int MinFarmSize = 4;
        public const int MaxTotalFarms = 8;
        private const float GapTiles = 4f;

        private static readonly object HandleMarker = new object();

        private static readonly ConditionalWeakTable<PyDroneHandle, object> SecondaryFarmHandles =
            new ConditionalWeakTable<PyDroneHandle, object>();

        private static readonly ConditionalWeakTable<ProgramState, PyDroneHandle> AwaitedSecondaryFarmHandles =
            new ConditionalWeakTable<ProgramState, PyDroneHandle>();

        private struct PendingSecondaryFarm
        {
            public int FarmIndex;
            public int RequestedSize;
            public PyFunction CopiedFunc;
            public FunctionNode FunctionNode;
            public Node CallerNode;
            public PyDroneHandle Handle;
        }

        private sealed class SecondaryFarmEntry
        {
            public GameObject Host;
            public SecondarySimRunner Runner;
        }

        private readonly object _stateLock = new object();
        private readonly List<SecondaryFarmEntry> _activeFarms = new List<SecondaryFarmEntry>();
        private readonly List<PendingSecondaryFarm> _pendingCreations = new List<PendingSecondaryFarm>();
        private int _nextFarmIndex = 2;
        private volatile bool _pendingClearAll;
        private volatile bool _pendingPrimaryResize;

        private void Awake()
        {
            Instance = this;
        }

        public static int GetMaxTotalFarmsForLevel(int unlockLevel)
        {
            switch (unlockLevel)
            {
                case 1:
                    return 2;
                case 2:
                    return 3;
                case 3:
                    return 4;
                case 4:
                    return 6;
                case 5:
                    return MaxTotalFarms;
                default:
                    return unlockLevel > 5 ? MaxTotalFarms : 1;
            }
        }

        public static bool IsSecondaryFarmHandle(PyDroneHandle handle)
        {
            return handle != null && SecondaryFarmHandles.TryGetValue(handle, out _);
        }

        public static void RegisterAwaitedSecondaryFarmHandle(ProgramState state, PyDroneHandle handle)
        {
            if (state != null && handle != null)
            {
                AwaitedSecondaryFarmHandles.Remove(state);
                AwaitedSecondaryFarmHandles.Add(state, handle);
            }
        }

        public static bool TryConsumeAwaitedSecondaryFarmHandle(ProgramState state, out PyDroneHandle handle)
        {
            handle = null;
            return state != null && AwaitedSecondaryFarmHandles.TryGetValue(state, out handle);
        }

        public static void ClearAwaitedSecondaryFarmHandle(ProgramState state)
        {
            if (state != null)
                AwaitedSecondaryFarmHandles.Remove(state);
        }

        public bool IsSecondarySim(Simulation sim)
        {
            if (sim == null)
                return false;

            lock (_stateLock)
            {
                for (int i = 0; i < _activeFarms.Count; i++)
                {
                    if (_activeFarms[i].Runner != null && _activeFarms[i].Runner.Sim == sim)
                        return true;
                }
            }
            return false;
        }

        public SecondarySimRunner FindRunnerByGrid(GridManager grid)
        {
            if (grid == null)
                return null;

            lock (_stateLock)
            {
                for (int i = 0; i < _activeFarms.Count; i++)
                {
                    SecondarySimRunner runner = _activeFarms[i].Runner;
                    if (runner != null && runner.Sim?.farm?.grid == grid)
                        return runner;
                }
            }
            return null;
        }

        public int GetTotalAllocatedSecondarySize(SecondarySimRunner excludeRunner = null)
        {
            lock (_stateLock)
            {
                if (_pendingClearAll)
                    return 0;

                int total = 0;
                for (int i = 0; i < _activeFarms.Count; i++)
                {
                    SecondarySimRunner runner = _activeFarms[i].Runner;
                    if (runner != null && runner != excludeRunner)
                        total += runner.AllocatedSize;
                }
                for (int i = 0; i < _pendingCreations.Count; i++)
                {
                    total += _pendingCreations[i].RequestedSize;
                }
                return total;
            }
        }

        public int GetActiveOrPendingSecondaryFarmCount()
        {
            lock (_stateLock)
            {
                if (_pendingClearAll)
                    return 0;

                return _activeFarms.Count + _pendingCreations.Count;
            }
        }

        public bool HasAnyActiveOrPendingSecondaryFarms()
        {
            lock (_stateLock)
            {
                if (_pendingClearAll)
                    return false;
                return _activeFarms.Count > 0 || _pendingCreations.Count > 0;
            }
        }

        public int GetGlobalMaxDrones(Farm fallbackFarm = null)
        {
            Simulation primarySim = MainSim.Inst != null
                ? Traverse.Create(MainSim.Inst).Field("sim").GetValue<Simulation>()
                : null;

            Farm referenceFarm = primarySim?.farm ?? fallbackFarm;
            if (referenceFarm == null)
                return 1;

            return Helper.NumDrones(referenceFarm.NumUnlocked("megafarm"));
        }

        public int GetGlobalActiveDroneCount(Execution currentExec = null)
        {
            int total = 0;

            Simulation primarySim = MainSim.Inst != null
                ? Traverse.Create(MainSim.Inst).Field("sim").GetValue<Simulation>()
                : null;

            Execution primaryExec = primarySim?.Execution;
            if (primaryExec != null && primaryExec.States != null)
            {
                total += primaryExec.States.Count(s => s != null);
            }
            else if (primarySim?.farm != null)
            {
                total += primarySim.farm.drones.Count(d => d != null);
            }
            else if (currentExec != null && currentExec.States != null && !IsSecondarySim(currentExec.sim))
            {
                total += currentExec.States.Count(s => s != null);
            }
            else
            {
                total += 1;
            }

            lock (_stateLock)
            {
                if (_pendingClearAll)
                    return total;

                for (int i = 0; i < _activeFarms.Count; i++)
                {
                    SecondarySimRunner runner = _activeFarms[i].Runner;
                    if (runner == null)
                        continue;

                    Execution secExec = runner.Sim?.Execution;
                    if (secExec != null && secExec.States != null)
                    {
                        int activeStates = secExec.States.Count(s => s != null);
                        total += activeStates > 0 ? activeStates : (runner.HasCompletedExecution ? 0 : 1);
                    }
                    else if (!runner.HasCompletedExecution)
                    {
                        total += 1;
                    }
                }

                total += _pendingCreations.Count;
            }

            return total;
        }

        private float ComputeTileOffsetForFarm(Simulation primarySim, int activeIndex)
        {
            float offset = Mathf.Max(MinFarmSize, primarySim.farm.grid.WorldSize.x) + GapTiles;
            lock (_stateLock)
            {
                for (int i = 0; i < activeIndex && i < _activeFarms.Count; i++)
                {
                    SecondarySimRunner prev = _activeFarms[i].Runner;
                    if (prev != null)
                    {
                        int prevWidth = prev.Sim != null ? prev.Sim.farm.grid.WorldSize.x : prev.AllocatedSize;
                        offset += Mathf.Max(MinFarmSize, prevWidth) + GapTiles;
                    }
                }
            }
            return offset;
        }

        private void DestroySingleSecondaryFarm(int activeIndex, bool restorePrimarySize)
        {
            SecondaryFarmEntry entry = null;
            lock (_stateLock)
            {
                if (activeIndex < 0 || activeIndex >= _activeFarms.Count)
                    return;

                entry = _activeFarms[activeIndex];
                _activeFarms.RemoveAt(activeIndex);
                if (_activeFarms.Count == 0 && _pendingCreations.Count == 0)
                    _nextFarmIndex = 2;
            }

            if (entry != null)
            {
                if (entry.Runner != null)
                    entry.Runner.Shutdown();
                if (entry.Host != null)
                    Destroy(entry.Host);
            }

            if (restorePrimarySize)
            {
                ResizePrimaryWorldSafely();
            }
        }

        public void DestroyAllSecondaryFarms(bool restorePrimarySize = true)
        {
            List<SecondaryFarmEntry> toDestroy;
            lock (_stateLock)
            {
                toDestroy = new List<SecondaryFarmEntry>(_activeFarms);
                _activeFarms.Clear();
                _pendingCreations.Clear();
                _nextFarmIndex = 2;
            }

            for (int i = 0; i < toDestroy.Count; i++)
            {
                if (toDestroy[i].Runner != null)
                    toDestroy[i].Runner.Shutdown();
                if (toDestroy[i].Host != null)
                    Destroy(toDestroy[i].Host);
            }

            if (restorePrimarySize)
            {
                ResizePrimaryWorldSafely();
            }
        }

        private void ResizePrimaryWorldSafely()
        {
            if (MainSim.Inst == null)
                return;

            Simulation primarySim = Traverse.Create(MainSim.Inst).Field("sim").GetValue<Simulation>();
            if (primarySim == null)
                return;

            object primaryLock = Traverse.Create(MainSim.Inst).Field("simLock").GetValue<object>() ?? new object();
            lock (primaryLock)
            {
                foreach (Drone drone in primarySim.farm.drones)
                {
                    if (drone != null)
                        drone.ResetPos();
                }
                primarySim.farm.grid.GenerateWorld();
            }
        }

        public void NotifySecondaryFarmSizeChanged(SecondarySimRunner runner, int newSize)
        {
            if (runner == null)
                return;

            runner.AllocatedSize = newSize;
            _pendingPrimaryResize = true;
        }

        public void OnPrimaryClearCalled(Execution primaryExec)
        {
            if (primaryExec != null && primaryExec.States != null)
            {
                foreach (ProgramState s in primaryExec.States)
                {
                    if (s != null && TryConsumeAwaitedSecondaryFarmHandle(s, out PyDroneHandle awaitedHandle))
                    {
                        if (awaitedHandle != null && awaitedHandle.returnValue == null)
                            awaitedHandle.returnValue = PyNone.Instance;

                        ClearAwaitedSecondaryFarmHandle(s);
                        s.OpCount = primaryExec.GlobalOpCount;
                        s.ReturnValue = PyNone.Instance;
                    }
                }
            }

            List<SecondarySimRunner> runnersToStop;
            lock (_stateLock)
            {
                for (int i = 0; i < _pendingCreations.Count; i++)
                {
                    if (_pendingCreations[i].Handle != null && _pendingCreations[i].Handle.returnValue == null)
                        _pendingCreations[i].Handle.returnValue = PyNone.Instance;
                }
                _pendingCreations.Clear();
                _pendingClearAll = true;
                runnersToStop = _activeFarms.Select(f => f.Runner).Where(r => r != null).ToList();
            }

            for (int i = 0; i < runnersToStop.Count; i++)
            {
                runnersToStop[i].StopScript();
            }
        }

        public void ProcessMainThreadRequests(MainSim mainSim)
        {
            if (mainSim == null)
                return;

            Simulation primarySim = Traverse.Create(mainSim).Field("sim").GetValue<Simulation>();
            if (primarySim == null)
                return;

            for (int i = _activeFarms.Count - 1; i >= 0; i--)
            {
                SecondarySimRunner runner = _activeFarms[i].Runner;
                if (runner != null && runner.HasCompletedExecution && !_pendingClearAll)
                {
                    DestroySingleSecondaryFarm(i, true);
                }
            }

            bool doClearAll;
            bool doPrimaryResize;
            List<PendingSecondaryFarm> creationsToRun = null;

            lock (_stateLock)
            {
                doClearAll = _pendingClearAll;
                doPrimaryResize = _pendingPrimaryResize;
                _pendingClearAll = false;
                _pendingPrimaryResize = false;

                if (!doClearAll && _pendingCreations.Count > 0)
                {
                    creationsToRun = new List<PendingSecondaryFarm>(_pendingCreations);
                    _pendingCreations.Clear();
                }
            }

            if (doClearAll)
            {
                DestroyAllSecondaryFarms(true);
            }

            if (creationsToRun != null && creationsToRun.Count > 0)
            {
                primarySim.farm.Unlock(TechTreePatch.SpawnFarmFunctionName, 1);

                var preparedEntries = new List<(PendingSecondaryFarm Req, SecondaryFarmEntry Entry, int ActiveIndex)>();
                lock (_stateLock)
                {
                    for (int i = 0; i < creationsToRun.Count; i++)
                    {
                        PendingSecondaryFarm req = creationsToRun[i];
                        GameObject host = new GameObject($"TFWR_Farm_{req.FarmIndex}_Host");
                        SecondarySimRunner runner = host.AddComponent<SecondarySimRunner>();
                        runner.FarmIndex = req.FarmIndex;
                        runner.AllocatedSize = req.RequestedSize;

                        int activeIndex = _activeFarms.Count;
                        var entry = new SecondaryFarmEntry { Host = host, Runner = runner };
                        _activeFarms.Add(entry);
                        preparedEntries.Add((req, entry, activeIndex));
                    }
                }

                ResizePrimaryWorldSafely();

                for (int i = 0; i < preparedEntries.Count; i++)
                {
                    var item = preparedEntries[i];
                    float tileOffset = ComputeTileOffsetForFarm(primarySim, item.ActiveIndex);
                    item.Entry.Runner.Initialize(mainSim, primarySim, item.Req.FarmIndex, item.Req.RequestedSize, tileOffset);
                    item.Entry.Host.AddComponent<FarmRenderer>();

                    PyDroneHandle started = item.Entry.Runner.StartPrimaryExecution(
                        item.Req.CopiedFunc,
                        item.Req.FunctionNode,
                        item.Req.CallerNode,
                        item.Req.Handle
                    );

                    if (started == null && item.Req.Handle != null && item.Req.Handle.returnValue == null)
                    {
                        item.Req.Handle.returnValue = PyNone.Instance;
                    }
                }
            }
            else if (doPrimaryResize)
            {
                ResizePrimaryWorldSafely();
            }
        }

        public void SyncAllCamerasAndStepRender(MainSim mainSim, bool stepSimulation)
        {
            if (mainSim == null)
                return;

            Simulation primarySim = Traverse.Create(mainSim).Field("sim").GetValue<Simulation>();
            if (primarySim == null)
                return;

            List<SecondarySimRunner> snapshot;
            lock (_stateLock)
            {
                if (_activeFarms.Count == 0)
                    return;
                snapshot = _activeFarms.Select(f => f.Runner).Where(r => r != null).ToList();
            }

            float cumulativeOffset = Mathf.Max(MinFarmSize, primarySim.farm.grid.WorldSize.x) + GapTiles;
            for (int i = 0; i < snapshot.Count; i++)
            {
                SecondarySimRunner runner = snapshot[i];
                if (stepSimulation)
                {
                    runner.StepAndUpdateRender(mainSim, cumulativeOffset);
                }
                else
                {
                    runner.SyncCameraTransform(mainSim, cumulativeOffset);
                }

                int farmWidth = runner.Sim != null ? runner.Sim.farm.grid.WorldSize.x : runner.AllocatedSize;
                cumulativeOffset += Mathf.Max(MinFarmSize, farmWidth) + GapTiles;
            }
        }

        public void StopAllSecondaryScripts()
        {
            List<SecondarySimRunner> snapshot;
            lock (_stateLock)
            {
                snapshot = _activeFarms.Select(f => f.Runner).Where(r => r != null).ToList();
            }

            for (int i = 0; i < snapshot.Count; i++)
            {
                snapshot[i].StopScript();
            }
        }

        public void SyncUnlockToAll(UnlockSO unlockSO, int level)
        {
            List<SecondarySimRunner> snapshot;
            lock (_stateLock)
            {
                snapshot = _activeFarms.Select(f => f.Runner).Where(r => r != null).ToList();
            }

            for (int i = 0; i < snapshot.Count; i++)
            {
                snapshot[i].SyncUnlock(unlockSO, level);
            }
        }

        private static void ValidateParams(List<IPyObject> parameters, List<Type> types, string function)
        {
            if (parameters.Count != types.Count)
            {
                PyTuple pyTuple = new PyTuple(parameters);
                throw new ExecuteException(CodeUtilities.LocalizeAndFormat("error_wrong_number_args", new object[]
                {
                    function + "()",
                    types.Count,
                    pyTuple
                }), -1, -1);
            }
            for (int i = 0; i < parameters.Count; i++)
            {
                if (!types[i].IsInstanceOfType(parameters[i]))
                {
                    throw new ExecuteException(CodeUtilities.LocalizeAndFormat("error_wrong_args", new object[]
                    {
                        i + 1,
                        function + "()",
                        parameters[i]
                    }), -1, -1);
                }
            }
        }

        // Signature: spawn_farm(function, size, *args)
        public static double SpawnFarmBuiltin(List<IPyObject> parameters, Simulation sim, Execution exec, int droneId)
        {
            if (parameters == null || parameters.Count < 2)
            {
                ValidateParams(
                    parameters ?? new List<IPyObject>(),
                    new List<Type> { typeof(PyFunction), typeof(PyNumber) },
                    "spawn_farm"
                );
            }

            ValidateParams(
                parameters.Take(2).ToList(),
                new List<Type> { typeof(PyFunction), typeof(PyNumber) },
                "spawn_farm"
            );

            PyFunction rawFunc = (PyFunction)parameters[0];
            if (rawFunc.syntaxTree == null)
            {
                throw new ExecuteException("error_spawn_drone_builtin", -1, -1);
            }

            PyNumber sizeNum = (PyNumber)parameters[1];
            int requestedSize = (int)Math.Round(sizeNum.num);

            sim.farm.AssertUnlocked(TechTreePatch.SecondFarmUnlockName, -1, -1);

            ProgramState callerState = exec.States[droneId];

            if (Instance == null || Instance.IsSecondarySim(sim))
            {
                callerState.ReturnValue = PyNone.Instance;
                return sim.operationOps;
            }

            int globalMaxDrones = Instance.GetGlobalMaxDrones(sim.farm);
            int globalActiveDrones = Instance.GetGlobalActiveDroneCount(exec);
            if (globalActiveDrones >= globalMaxDrones)
            {
                callerState.ReturnValue = PyNone.Instance;
                return sim.operationOps;
            }

            int unlockLevel = sim.farm.NumUnlocked(TechTreePatch.SecondFarmUnlockName);
            int maxTotalFarmsByTier = GetMaxTotalFarmsForLevel(unlockLevel);
            int maxScale = Helper.WorldSizeScale(sim.farm.NumUnlocked("expand"));
            int maxTotalFarmsByGrid = maxScale / MinFarmSize;
            int effectiveMaxTotalFarms = Math.Min(maxTotalFarmsByTier, maxTotalFarmsByGrid);
            int maxSecondaryFarms = Math.Max(0, effectiveMaxTotalFarms - 1);

            int activeOrPendingSecondary = Instance.GetActiveOrPendingSecondaryFarmCount();
            int usedBySecondaryFarms = Instance.GetTotalAllocatedSecondarySize();
            int remainingSpareForNewFarm = maxScale - MinFarmSize - usedBySecondaryFarms;

            if (requestedSize < MinFarmSize ||
                requestedSize > remainingSpareForNewFarm ||
                activeOrPendingSecondary >= maxSecondaryFarms)
            {
                callerState.ReturnValue = PyNone.Instance;
                return sim.operationOps;
            }

            Dictionary<object, object> copyMap = new Dictionary<object, object>();
            PyFunction copiedFunc = (PyFunction)rawFunc.DeepCopy(copyMap);
            FunctionNode functionNode = (FunctionNode)copiedFunc.syntaxTree;

            List<IPyObject> copiedArgs = new List<IPyObject>();
            foreach (IPyObject arg in parameters.Skip(2))
            {
                copiedArgs.Add(arg.DeepCopy(copyMap));
            }
            functionNode.Arguments = copiedArgs;

            PyDroneHandle queuedHandle;
            lock (Instance._stateLock)
            {
                int farmIndex = Instance._nextFarmIndex++;
                queuedHandle = new PyDroneHandle(0, farmIndex);
                SecondaryFarmHandles.Add(queuedHandle, HandleMarker);

                Instance._pendingCreations.Add(new PendingSecondaryFarm
                {
                    FarmIndex = farmIndex,
                    RequestedSize = requestedSize,
                    CopiedFunc = copiedFunc,
                    FunctionNode = functionNode,
                    CallerNode = callerState.CurrentExecutingNode,
                    Handle = queuedHandle
                });
            }

            foreach (Drone drone in sim.farm.drones)
            {
                if (drone != null)
                    drone.ResetPos();
            }
            sim.farm.grid.GenerateWorld();

            callerState.ReturnValue = queuedHandle;
            return sim.actionOps;
        }
    }

    [HarmonyPatch(typeof(BuiltinFunctions), nameof(BuiltinFunctions.Functions), MethodType.Getter)]
    public static class BuiltinFunctionsSpawnFarmPatch
    {
        [HarmonyPostfix]
        public static void Postfix(Dictionary<string, PyFunction> __result)
        {
            if (__result != null && !__result.ContainsKey("spawn_farm"))
            {
                __result["spawn_farm"] = new PyFunction(
                    "spawn_farm",
                    new Func<List<IPyObject>, Simulation, Execution, int, double>(SecondFarmManager.SpawnFarmBuiltin),
                    null,
                    false
                );
            }
        }
    }

    [HarmonyPatch(typeof(GridManager), "UpdateWorldSize")]
    public static class GridManagerSharedBudgetPatch
    {
        private static readonly PropertyInfo WorldSizeProp =
            typeof(GridManager).GetProperty(nameof(GridManager.WorldSize));

        [HarmonyPostfix]
        public static void Postfix(GridManager __instance, Vector2Int ___worldSizeOverride, int ___sizeLimit)
        {
            if (___worldSizeOverride.x > 0 && ___worldSizeOverride.y > 0)
                return;

            if (__instance.farm == null || SecondFarmManager.Instance == null)
                return;

            int fullScale = Helper.WorldSizeScale(__instance.farm.NumUnlocked("expand"));
            SecondarySimRunner secondaryRunner = SecondFarmManager.Instance.FindRunnerByGrid(__instance);

            if (secondaryRunner != null)
            {
                int farm1Size = SecondFarmManager.MinFarmSize;
                if (MainSim.Inst != null)
                {
                    Simulation primarySim = Traverse.Create(MainSim.Inst).Field("sim").GetValue<Simulation>();
                    if (primarySim != null)
                        farm1Size = Math.Max(SecondFarmManager.MinFarmSize, primarySim.farm.grid.WorldSize.x);
                }

                int otherSecondaryTotal = SecondFarmManager.Instance.GetTotalAllocatedSecondarySize(secondaryRunner);
                int maxAvailableForThisFarm = Math.Max(SecondFarmManager.MinFarmSize, fullScale - farm1Size - otherSecondaryTotal);
                int desiredSize = ___sizeLimit > 0 ? ___sizeLimit : secondaryRunner.AllocatedSize;
                int clampedSize = Math.Max(SecondFarmManager.MinFarmSize, Math.Min(desiredSize, maxAvailableForThisFarm));

                WorldSizeProp?.SetValue(__instance, new Vector2Int(clampedSize, clampedSize));

                if (clampedSize != secondaryRunner.AllocatedSize)
                {
                    SecondFarmManager.Instance.NotifySecondaryFarmSizeChanged(secondaryRunner, clampedSize);
                }
            }
            else if (SecondFarmManager.Instance.HasAnyActiveOrPendingSecondaryFarms())
            {
                int totalSecondary = SecondFarmManager.Instance.GetTotalAllocatedSecondarySize();
                int minPrimary = Math.Min(fullScale, SecondFarmManager.MinFarmSize);
                int maxAvailableForFarm1 = Math.Max(minPrimary, fullScale - totalSecondary);
                int clampedFarm1 = (___sizeLimit > 0 && ___sizeLimit < maxAvailableForFarm1)
                    ? Math.Max(minPrimary, ___sizeLimit)
                    : maxAvailableForFarm1;

                WorldSizeProp?.SetValue(__instance, new Vector2Int(clampedFarm1, clampedFarm1));
            }
        }
    }

    [HarmonyPatch(typeof(CameraController), "Update")]
    public static class CameraControllerZoomSyncPatch
    {
        [HarmonyPostfix]
        public static void Postfix()
        {
            if (SecondFarmManager.Instance != null && MainSim.Inst != null)
            {
                SecondFarmManager.Instance.SyncAllCamerasAndStepRender(MainSim.Inst, false);
            }
        }
    }

    [HarmonyPatch(typeof(Execution), "ApplySideEffect")]
    public static class ExecutionFarm2SideEffectPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(Execution __instance, int droneId, ref double __result)
        {
            if (SecondFarmManager.Instance == null)
                return true;

            ProgramState state = __instance.States[droneId];
            if (state == null)
                return true;

            if (state.currentSideEffect == SideEffect.RunLeaderboard)
            {
                throw new ExecuteException("Leaderboards are disabled while the Multi-Farm mod is active.", -1, -1);
            }

            if (state.currentSideEffect == SideEffect.SpawnDrone)
            {
                int globalActive = SecondFarmManager.Instance.GetGlobalActiveDroneCount(__instance);
                int globalMax = SecondFarmManager.Instance.GetGlobalMaxDrones(__instance.sim.farm);
                if (globalActive >= globalMax)
                {
                    state.ReturnValue = PyNone.Instance;
                    state.OpCount += __instance.sim.operationOps;
                    __result = __instance.sim.operationOps;
                    return false;
                }
                return true;
            }

            if (state.currentSideEffect == SideEffect.NumDrones)
            {
                int globalActive = SecondFarmManager.Instance.GetGlobalActiveDroneCount(__instance);
                state.ReturnValue = new PyNumber((double)globalActive);
                state.OpCount += __instance.sim.operationOps;
                __result = __instance.sim.operationOps;
                return false;
            }

            if (state.currentSideEffect == SideEffect.MaxDrones)
            {
                int globalMax = SecondFarmManager.Instance.GetGlobalMaxDrones(__instance.sim.farm);
                state.ReturnValue = new PyNumber((double)globalMax);
                state.OpCount += __instance.sim.operationOps;
                __result = __instance.sim.operationOps;
                return false;
            }

            if (state.currentSideEffect == SideEffect.Await)
            {
                PyDroneHandle handle = state.currentSideEffectArgument as PyDroneHandle;
                if (!SecondFarmManager.IsSecondaryFarmHandle(handle))
                    return true;

                if (handle.returnValue != null)
                {
                    state.ReturnValue = handle.returnValue.DeepCopy(new Dictionary<object, object>());
                }
                else
                {
                    SecondFarmManager.RegisterAwaitedSecondaryFarmHandle(state, handle);
                }

                state.OpCount += __instance.sim.operationOps;
                __result = __instance.sim.operationOps;
                return false;
            }

            return true;
        }

        [HarmonyPostfix]
        public static void Postfix(Execution __instance, int droneId)
        {
            ProgramState state = __instance.States[droneId];
            if (state == null || state.currentSideEffect != SideEffect.Clear)
                return;

            if (SecondFarmManager.Instance == null || SecondFarmManager.Instance.IsSecondarySim(__instance.sim))
                return;

            SecondFarmManager.Instance.OnPrimaryClearCalled(__instance);
        }
    }

    [HarmonyPatch(typeof(ProgramState), nameof(ProgramState.PerformExecutionStep))]
    public static class ProgramStateAwaitFarm2Patch
    {
        [HarmonyPrefix]
        public static bool Prefix(ProgramState __instance, out bool activeDroneExecutedStep)
        {
            activeDroneExecutedStep = false;

            if (!SecondFarmManager.TryConsumeAwaitedSecondaryFarmHandle(__instance, out PyDroneHandle handle))
                return true;

            if (handle.returnValue != null)
            {
                SecondFarmManager.ClearAwaitedSecondaryFarmHandle(__instance);
                __instance.ReturnValue = handle.returnValue.DeepCopy(new Dictionary<object, object>());
                return true;
            }

            __instance.AddAndConsumeOps(1.0);
            return false;
        }
    }

    [HarmonyPatch(typeof(Simulation), nameof(Simulation.StopProgramExecution))]
    public static class SimulationStopSyncPatch
    {
        [HarmonyPostfix]
        public static void Postfix(Simulation __instance)
        {
            if (SecondFarmManager.Instance == null || SecondFarmManager.Instance.IsSecondarySim(__instance))
                return;

            bool naturalEnd = __instance.Execution != null &&
                              Traverse.Create(__instance.Execution).Field("stopped").GetValue<bool>();

            if (!naturalEnd)
            {
                SecondFarmManager.Instance.StopAllSecondaryScripts();
            }
        }
    }

    [HarmonyPatch(typeof(MainSim))]
    public static class MainSimMultiFarmPatches
    {
        [HarmonyPatch("Awake")]
        [HarmonyPostfix]
        public static void AwakePostfix(MainSim __instance)
        {
            if (__instance.GetComponent<SecondFarmManager>() == null)
                __instance.gameObject.AddComponent<SecondFarmManager>();
        }

        [HarmonyPatch(nameof(MainSim.SetupSim))]
        [HarmonyPostfix]
        public static void SetupSimPostfix(MainSim __instance)
        {
            if (SecondFarmManager.Instance == null)
                return;

            SecondFarmManager.Instance.DestroyAllSecondaryFarms(false);
            if (__instance.IsUnlocked(TechTreePatch.SecondFarmUnlockName))
            {
                Simulation primarySim = Traverse.Create(__instance).Field("sim").GetValue<Simulation>();
                primarySim?.farm.Unlock(TechTreePatch.SpawnFarmFunctionName, 1);
            }
        }

        [HarmonyPatch(nameof(MainSim.UnlockOrUpgrade))]
        [HarmonyPostfix]
        public static void UnlockOrUpgradePostfix(MainSim __instance, UnlockSO unlockSO, bool __result)
        {
            if (!__result || unlockSO == null || SecondFarmManager.Instance == null)
                return;

            if (unlockSO.unlockName == TechTreePatch.SecondFarmUnlockName)
            {
                Simulation primarySim = Traverse.Create(__instance).Field("sim").GetValue<Simulation>();
                primarySim?.farm.Unlock(TechTreePatch.SpawnFarmFunctionName, 1);
            }
            else
            {
                int newLevel = __instance.NumUnlocked(unlockSO.unlockName);
                SecondFarmManager.Instance.SyncUnlockToAll(unlockSO, newLevel);
            }
        }

        [HarmonyPatch("Update")]
        [HarmonyPrefix]
        public static void UpdatePrefix(MainSim __instance)
        {
            SecondFarmManager.Instance?.ProcessMainThreadRequests(__instance);
        }

        [HarmonyPatch("Update")]
        [HarmonyPostfix]
        public static void UpdatePostfix(MainSim __instance)
        {
            SecondFarmManager.Instance?.SyncAllCamerasAndStepRender(__instance, true);
        }

        [HarmonyPatch("OnDestroy")]
        [HarmonyPrefix]
        public static void OnDestroyPrefix()
        {
            SecondFarmManager.Instance?.DestroyAllSecondaryFarms(false);
        }
    }
}