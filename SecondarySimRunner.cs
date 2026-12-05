using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Core.Platform;
using HarmonyLib;
using Platforms;
using UnityEngine;

namespace TFWR_MultiFarm
{
    public class SecondarySimRunner : MonoBehaviour, ISimRunner
    {
        private Simulation _sim;
        private Transform _sceneScaler;
        private readonly object _simLock = new object();
        private readonly object _matrixLock = new object();
        private Matrix4x4 _toMainLocalMatrix = Matrix4x4.identity;
        private volatile bool _disposed;
        private volatile bool _hasStartedExecution;
        private volatile bool _executionCompleted;
        private volatile float _currentTileOffsetX;
        private Duration _goalTime;
        private PyDroneHandle _rootHandle;

        private RenderPackage _renderPackage = new RenderPackage();
        private RenderPackage _nextRenderPackage = new RenderPackage();
        private RenderPackage _spareRenderPackage = new RenderPackage();
        private bool _rebuildMeshesOnNextRenderPackage = true;

        public int FarmIndex { get; set; }
        public int AllocatedSize { get; set; }

        public float CurrentTileOffsetX
        {
            get => _currentTileOffsetX;
            private set => _currentTileOffsetX = value;
        }

        public Simulation Sim => _sim;

        public bool HasCompletedExecution => _executionCompleted;

        public int RenderLayer => 0;

        public Vector3 PiggyBankPosition =>
            MainSim.Inst != null ? MainSim.Inst.PiggyBankPosition : Vector3.zero;

        public Transform SceneScaler => _sceneScaler;

        public global::Logger Logger =>
            MainSim.Inst != null ? MainSim.Inst.Logger : null;

        public int HarvestFactor =>
            MainSim.Inst != null ? MainSim.Inst.HarvestFactor : 1;

        public bool RecordsAchievements => true;

        public double TimeFactor
        {
            get => MainSim.Inst != null ? MainSim.Inst.TimeFactor : 1.0;
            set
            {
                if (MainSim.Inst != null)
                    MainSim.Inst.TimeFactor = value;
            }
        }

        public EDlcMask InstalledDlcs =>
            _sim != null ? _sim.farm.installedDlcs : PlatformManager.InstalledDlcs;

        public bool StepByStepMode
        {
            get
            {
                lock (_simLock)
                {
                    return _sim != null && _sim.IsExecuting() && _sim.stepByStepMode;
                }
            }
            set
            {
                lock (_simLock)
                {
                    if (_sim != null && _sim.IsExecuting() && _sim.stepByStepMode != value)
                    {
                        _sim.stepByStepMode = value;
                        _sim.NextExecutionStep();
                    }
                }
            }
        }

        public void ScheduleLeaderboardStart(MainSim.LeaderboardStartArgs startArgs)
        {
            MainSim.Inst?.ScheduleLeaderboardStart(startArgs);
        }

        public void Initialize(MainSim mainSim, Simulation primarySim, int farmIndex, int initialSize, float initialTileOffsetX)
        {
            FarmIndex = farmIndex;
            AllocatedSize = initialSize;
            CurrentTileOffsetX = initialTileOffsetX;

            Transform mainScaler = mainSim.SceneScaler;
            var scalerGo = new GameObject($"TFWR_Farm_{farmIndex}_SceneScaler");
            scalerGo.transform.SetParent(mainScaler.parent, false);
            scalerGo.transform.localRotation = mainScaler.localRotation;
            scalerGo.transform.localScale = mainScaler.localScale;
            _sceneScaler = scalerGo.transform;

            IEnumerable<string> currentUnlocks = primarySim.farm.SerializeUnlocks();
            ItemBlock sharedInventory = primarySim.farm.Items;

            _sim = new Simulation(
                this,
                PlatformManager.InstalledDlcs,
                currentUnlocks,
                sharedInventory,
                "",
                "",
                LeaderboardType.none,
                true,
                -1,
                null,
                null,
                false,
                200.0,
                1.0,
                default(Vector2Int),
                0,
                null,
                null,
                null
            );

            lock (_simLock)
            {
                Traverse.Create(_sim.farm.grid).Field("sizeLimit").SetValue(initialSize);
                _sim.farm.grid.GenerateWorld();
                EnsureChunksAllocated();
                foreach (Drone drone in _sim.farm.drones)
                {
                    drone?.ResetPos();
                }
                _rebuildMeshesOnNextRenderPackage = true;
            }

            SyncCameraTransform(mainSim, initialTileOffsetX);
            StepAndUpdateRender(mainSim, initialTileOffsetX);

            new Thread(SimulationLoop)
            {
                IsBackground = true,
                Priority = global::System.Threading.ThreadPriority.AboveNormal
            }.Start();

            Plugin.Log.LogInfo($"Farm {farmIndex} initialized at {_sim.farm.grid.WorldSize.x}x{_sim.farm.grid.WorldSize.y} (offset {initialTileOffsetX}).");
        }

        private float EnsureChunksAllocated()
        {
            float avgDepth = _sim.farm.grid.ComputeAverageDepth();
            _sim.farm.grid.EnsureChunksThroughDepth(
                DesignConstants.Inst.farmRenderer.MaxVisibleDepth(
                    _sim.farm.grid.WorldSize,
                    avgDepth,
                    (float)_sim.farm.grid.maxUncoveredDepth,
                    _sim.farm.IsDlcInstalled(EDlcType.Mining)
                )
            );
            return avgDepth;
        }

        private void SimulationLoop()
        {
            try
            {
                while (!_disposed)
                {
                    Simulation simulation = _sim;
                    if (simulation == null)
                    {
                        Thread.Sleep(10);
                        continue;
                    }

                    try
                    {
                        simulation.RunNextStep(_goalTime, _simLock, false);

                        if (_hasStartedExecution && !simulation.IsExecuting())
                        {
                            if (_rootHandle != null && _rootHandle.returnValue == null)
                                _rootHandle.returnValue = PyNone.Instance;
                            _executionCompleted = true;
                        }
                    }
                    catch (Exception ex) when (!(ex is ThreadAbortException))
                    {
                        Debug.LogException(ex);
                        lock (_simLock)
                        {
                            try
                            {
                                simulation.Execution?.StopWithUnexpectedError(ex);
                            }
                            catch (Exception ex2) when (!(ex2 is ThreadAbortException))
                            {
                                Debug.LogException(ex2);
                                simulation.StopProgramExecution();
                            }
                        }
                        if (_rootHandle != null && _rootHandle.returnValue == null)
                            _rootHandle.returnValue = PyNone.Instance;
                        _executionCompleted = true;
                    }
                }
            }
            catch (ThreadAbortException)
            {
            }
            catch (Exception ex3)
            {
                Debug.LogException(ex3);
            }
        }

        public void SyncCameraTransform(MainSim mainSim, float tileOffsetFromPrimary)
        {
            CurrentTileOffsetX = tileOffsetFromPrimary;

            if (_sceneScaler == null || mainSim == null || mainSim.SceneScaler == null)
                return;

            Transform mainScaler = mainSim.SceneScaler;
            _sceneScaler.localScale = mainScaler.localScale;
            _sceneScaler.localRotation = mainScaler.localRotation;

            float localOffsetX = -tileOffsetFromPrimary;
            _sceneScaler.localPosition = new Vector3(
                mainScaler.localPosition.x + localOffsetX * mainScaler.localScale.x,
                mainScaler.localPosition.y,
                mainScaler.localPosition.z
            );

            Matrix4x4 toMainLocal = mainScaler.worldToLocalMatrix * _sceneScaler.localToWorldMatrix;
            lock (_matrixLock)
            {
                _toMainLocalMatrix = toMainLocal;
            }
        }

        private Vector3 ToMainLocalPos(Vector3 localPos)
        {
            lock (_matrixLock)
            {
                return _toMainLocalMatrix.MultiplyPoint3x4(localPos);
            }
        }

        public void StepAndUpdateRender(MainSim mainSim, float tileOffsetFromPrimary)
        {
            if (_sim == null)
                return;

            SyncCameraTransform(mainSim, tileOffsetFromPrimary);

            lock (_simLock)
            {
                float dt = Mathf.Min(Time.deltaTime, 0.2f);
                _goalTime = _sim.CurrentTime + Duration.FromSeconds((double)dt * TimeFactor);

                float avgDepth = EnsureChunksAllocated();
                UpdateRenderPackage(avgDepth);
                _sim.farm.grid.groundData.positionsDirty.SetAll(false);
                Monitor.Pulse(_simLock);
            }
        }

        private void UpdateRenderPackage(float averageDepth)
        {
            _nextRenderPackage.droneMeshes.Clear();
            foreach (Drone drone in _sim.farm.drones.Where(d => d != null))
            {
                drone.TryUpdateHeight(-1.0);
                _nextRenderPackage.droneMeshes.Add(new ValueTuple<HatSO, bool, Matrix4x4, float>(
                    drone.hat.hatSO,
                    _sim.IsExecuting() && _sim.farm.mainDroneId == drone.DroneId && _sim.Paused,
                    drone.GetTransform(),
                    drone.GetDiggingTimeRemaining()
                ));
            }

            if (_sim.farm.drones.Count > _sim.farm.mainDroneId && _sim.farm.drones[_sim.farm.mainDroneId] != null)
            {
                Drone mainDrone = _sim.farm.drones[_sim.farm.mainDroneId];
                int depth = _sim.farm.grid.CellAt(mainDrone.pos).depth;
                _nextRenderPackage.dronePos = new Vector3Int(mainDrone.pos.x, mainDrone.pos.y, depth);
                _nextRenderPackage.mainDroneLocalPosition = mainDrone.GetTransform().GetPosition();
            }

            _nextRenderPackage.farmMeshes.Clear();
            Span<GridManager.Cell> span = _sim.farm.grid.cells.AsSpan();
            for (int i = 0; i < span.Length; i++)
            {
                ref GridManager.Cell cell = ref span[i];
                if (cell.entity != null)
                {
                    foreach (ValueTuple<Mesh, Matrix4x4> meshTuple in cell.entity.GetMeshes())
                    {
                        _nextRenderPackage.farmMeshes.Add(new ValueTuple<Mesh, Matrix4x4>(meshTuple.Item1, meshTuple.Item2));
                    }
                }
            }

            int cellCount = _sim.farm.grid.cells.Length;
            if (_nextRenderPackage.cellDepths == null || _nextRenderPackage.cellDepths.Length != cellCount)
                _nextRenderPackage.cellDepths = new int[cellCount];
            if (_nextRenderPackage.cellWaterVolumes == null || _nextRenderPackage.cellWaterVolumes.Length != cellCount)
                _nextRenderPackage.cellWaterVolumes = new double[cellCount];

            for (int j = 0; j < cellCount; j++)
            {
                _nextRenderPackage.cellDepths[j] = _sim.farm.grid.cells[j].depth;
                _nextRenderPackage.cellWaterVolumes[j] = _sim.farm.grid.cells[j].waterVolume;
            }

            if (_nextRenderPackage.groundData == null)
                _nextRenderPackage.groundData = new GroundData(_sim.farm.grid.groundData);
            else
                _nextRenderPackage.groundData = _sim.farm.grid.groundData.CopyWithReuse(_nextRenderPackage.groundData);

            _nextRenderPackage.averageDepth = averageDepth;
            _nextRenderPackage.rebuildMeshes = _rebuildMeshesOnNextRenderPackage;
            _nextRenderPackage.minDepth = int.MaxValue;
            _nextRenderPackage.maxDepth = int.MinValue;

            for (int k = 0; k < _nextRenderPackage.cellDepths.Length; k++)
            {
                _nextRenderPackage.minDepth = Math.Min(_nextRenderPackage.minDepth, _nextRenderPackage.cellDepths[k]);
                _nextRenderPackage.maxDepth = Math.Max(_nextRenderPackage.maxDepth, _nextRenderPackage.cellDepths[k]);
            }

            RenderPackage current = _nextRenderPackage;
            RenderPackage spare = _spareRenderPackage;
            RenderPackage previous = _renderPackage;
            _renderPackage = current;
            _nextRenderPackage = spare;
            _spareRenderPackage = previous;

            _rebuildMeshesOnNextRenderPackage = false;
            _nextRenderPackage.vfxCalls.Clear();
            _nextRenderPackage.crumblingBlocks.Clear();
            _nextRenderPackage.slidingBlocks.Clear();
        }

        public PyDroneHandle StartPrimaryExecution(PyFunction copiedFunc, FunctionNode functionNode, Node callerNode, PyDroneHandle existingHandle = null)
        {
            if (_sim == null || copiedFunc == null || functionNode == null)
                return null;

            lock (_simLock)
            {
                int execId = MainSim.Inst != null ? MainSim.Inst.executionId++ : 1;
                Execution farmExec = new Execution(_sim, functionNode, execId);
                farmExec.States[0].PushScope(new Scope(functionNode, null, copiedFunc.parentScope, functionNode.Vars));

                PyDroneHandle handle = existingHandle ?? new PyDroneHandle(0, _sim.farm.droneGeneration);
                _rootHandle = handle;
                farmExec.States[0].DroneHandle = handle;
                farmExec.States[0].CurrentExecutingNode = callerNode;

                _sim.stepByStepMode = false;
                _hasStartedExecution = true;
                _executionCompleted = false;
                _sim.StartProgramExecution(farmExec);
                Monitor.Pulse(_simLock);
                return handle;
            }
        }

        public void StopScript()
        {
            if (_sim == null)
                return;

            lock (_simLock)
            {
                _sim.StopProgramExecution();
                if (_rootHandle != null && _rootHandle.returnValue == null)
                    _rootHandle.returnValue = PyNone.Instance;
                Monitor.Pulse(_simLock);
            }
        }

        public void SyncUnlock(UnlockSO unlockSO, int level)
        {
            if (_sim == null || unlockSO == null)
                return;

            lock (_simLock)
            {
                _sim.farm.Unlock(unlockSO.unlockName, level);
                _sim.farm.UnlockAllIn(unlockSO);
                if (unlockSO.unlockName == "expand")
                {
                    foreach (Drone drone in _sim.farm.drones)
                    {
                        drone?.ResetPos();
                    }
                    _sim.farm.grid.GenerateWorld();
                    EnsureChunksAllocated();
                }
                _rebuildMeshesOnNextRenderPackage = true;
            }
        }

        public RenderPackage GetRenderPackage() => _renderPackage;

        public void SetDirty()
        {
            if (MainSim.Inst != null)
                MainSim.Inst.SetDirty();
        }

        public void PlaySound(SoundEffectType sound, Vector2Int farmPos)
        {
            if (TimeFactor < 2.0 && !SoundManager.IsThrottled() && _sim != null)
            {
                SoundManager.EnqueueSound(sound, _sim.farm.grid.CellToLocal(farmPos));
            }
        }

        public void PlayEffect(VFXType effect, Vector3 localPos, bool changeColor = false, Color color = default(Color), string text = null, float lifetime = 0f, float crumblePushAngle = 0f)
        {
            if (TimeFactor >= 2.0 || MainSim.Inst == null)
                return;

            MainSim.Inst.PlayEffect(effect, ToMainLocalPos(localPos), changeColor, color, text, lifetime, crumblePushAngle);
        }

        public void CollectItemEffect(int item, Vector3 localPos)
        {
            if (TimeFactor >= 2.0 || MainSim.Inst == null)
                return;

            MainSim.Inst.CollectItemEffect(item, ToMainLocalPos(localPos));
        }

        public void CrumbleEffect(Vector3Int blockPos)
        {
            lock (_simLock)
            {
                if (TimeFactor < 2.0 && DesignConstants.Inst.vfx.crumbleEffectExpectedCountLimit > 0)
                {
                    _nextRenderPackage.crumblingBlocks.Add(new CrumblingBlockCall { pos = blockPos });
                }
            }
        }

        public void SlideBlockEffect(Vector2Int sourcePos, Vector2Int targetPos)
        {
            if (TimeFactor >= 2.0 || _sim == null)
                return;

            lock (_simLock)
            {
                _nextRenderPackage.slidingBlocks.Add(new SlidingBlockCall
                {
                    sourcePos = sourcePos,
                    targetPos = targetPos,
                    targetDepth = _sim.farm.grid.CellAt(targetPos).depth,
                    lifetimeCount = 1
                });
            }
        }

        public void SlideAndPopBlockEffect(Vector2Int sourcePos, Vector2Int targetPos, int targetDepth, int lifetimeCount)
        {
            if (TimeFactor >= 2.0)
                return;

            lock (_simLock)
            {
                _nextRenderPackage.slidingBlocks.Add(new SlidingBlockCall
                {
                    sourcePos = sourcePos,
                    targetPos = targetPos,
                    targetDepth = targetDepth,
                    lifetimeCount = Mathf.Max(1, lifetimeCount),
                    popEffect = true
                });
            }
        }

        public void DelayedPopBlockEffect(Vector3Int blockPos, float delay, Vector3 popVelocity)
        {
            if (TimeFactor >= 2.0)
                return;

            Vector3 dampedVelocity = new Vector3(
                popVelocity.x * 0.25f,
                popVelocity.y,
                popVelocity.z * 0.25f
            );

            lock (_simLock)
            {
                _nextRenderPackage.slidingBlocks.Add(new SlidingBlockCall
                {
                    sourcePos = (Vector2Int)blockPos,
                    targetPos = (Vector2Int)blockPos,
                    targetDepth = blockPos.z,
                    lifetimeCount = 1,
                    popEffect = true,
                    startAtTarget = true,
                    overrideDuration = true,
                    duration = delay,
                    overridePopVelocity = true,
                    popVelocity = dampedVelocity
                });
            }
        }

        public void BlinkEffect(Node node)
        {
            BlinkManager.Inst?.EnqueueBlink(node);
        }

        public void Shutdown()
        {
            _disposed = true;
            lock (_simLock)
            {
                _sim?.StopProgramExecution();
                if (_rootHandle != null && _rootHandle.returnValue == null)
                    _rootHandle.returnValue = PyNone.Instance;
                Monitor.PulseAll(_simLock);
            }
            if (_sceneScaler != null)
                Destroy(_sceneScaler.gameObject);
        }

        private void OnDestroy()
        {
            Shutdown();
        }
    }
}