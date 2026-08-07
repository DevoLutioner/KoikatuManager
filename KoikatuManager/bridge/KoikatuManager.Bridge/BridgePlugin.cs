using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

[assembly: AssemblyVersion("2.6.0.0")]
[assembly: AssemblyFileVersion("2.6.0.0")]

namespace KoikatuManager.Bridge
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    [BepInProcess("CharaStudio.exe")]
    [BepInProcess("Koikatu.exe")]
    [BepInProcess("KoikatuVR.exe")]
    public sealed class BridgePlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "codex.koikatumanager.bridge";
        public const string PluginName = "Koikatu Manager Bridge";
        public const string PluginVersion = "2.6.0";

        private static BridgePlugin _instance;
        private readonly object _logGate = new object();
        private readonly Queue<string> _recentErrors = new Queue<string>();
        private string _instanceName;
        private string _bridgeRoot;
        private string _rescueRoot;
        private string _checkpointRoot;
        private string _sessionId;
        private float _nextCapture;
        private float _nextHeartbeat;
        private float _nextPeriodicCheckpoint;
        private long _heartbeatSequence;
        private bool _commandRunning;
        private bool _checkpointRunning;
        private bool _sceneDirty = true;
        private bool _isStudio;
        private string _activeOperation;
        private string _activeSubject;
        private string _lastSceneSubject;
        private DateTimeOffset? _operationStartedAt;
        private DateTimeOffset? _operationLastProgressAt;
        private int _operationStartedFrame;
        private int _operationObjectCount;
        private bool _activeOperationIsSceneLoad;
        private bool _operationUsesResourceCount;
        private int _lastResourceObjectCount = -1;
        private int _lastResourceTextureCount = -1;
        private string _lastCheckpointPath;
        private DateTimeOffset? _lastCheckpointAt;
        private string _rescueStatus = "Unavailable";
        private string _lastErrorSignature;
        private DateTimeOffset _lastErrorAt;
        private int _repeatedErrorCount;
        private int _lastIncidentRepeatCount;
        private Harmony _harmony;
        private ConfigEntry<bool> _rescueEnabled;
        private ConfigEntry<int> _periodicCheckpointMinutes;
        private ConfigEntry<bool> _checkpointBeforeCharacterChange;
        private ConfigEntry<bool> _checkpointBeforeSceneLoad;
        private ConfigEntry<int> _repeatedErrorThreshold;

        private void Awake()
        {
            _instance = this;
            _instanceName = DetectInstanceName(Paths.GameRootPath);
            _bridgeRoot = Path.Combine(
                Path.Combine(
                    Path.Combine(
                        Path.Combine(Paths.GameRootPath, "BepInEx"),
                        "cache"),
                    "KoikatuManager"),
                "Bridge");
            _rescueRoot = Path.Combine(
                Path.Combine(
                    Path.Combine(Paths.GameRootPath, "UserData"),
                    "KoikatuManager"),
                "Rescue");
            _checkpointRoot = Path.Combine(_rescueRoot, "Checkpoints");
            _isStudio = Process.GetCurrentProcess().ProcessName.Equals(
                "CharaStudio",
                StringComparison.OrdinalIgnoreCase);

            _rescueEnabled = Config.Bind(
                "Studio Rescue",
                "Enabled",
                true,
                "Enable manager-owned Studio checkpoints and incident evidence.");
            _periodicCheckpointMinutes = Config.Bind(
                "Studio Rescue",
                "Periodic Checkpoint Minutes",
                5,
                "Minutes between independent rescue checkpoints while Studio is being edited.");
            _checkpointBeforeCharacterChange = Config.Bind(
                "Studio Rescue",
                "Checkpoint Before Character Change",
                true,
                "Create a checkpoint before adding or replacing a character.");
            _checkpointBeforeSceneLoad = Config.Bind(
                "Studio Rescue",
                "Checkpoint Before Scene Load",
                true,
                "Create a checkpoint before loading or importing a Studio scene.");
            _repeatedErrorThreshold = Config.Bind(
                "Studio Rescue",
                "Repeated Error Threshold",
                12,
                "Number of matching errors required before an incident is recorded.");

            Directory.CreateDirectory(_bridgeRoot);
            if (_isStudio)
            {
                InitializeStudioRescue();
                string startupSubject = FindCommandLineSubject();
                if (!String.IsNullOrEmpty(startupSubject))
                {
                    BeginObservedOperation(
                        "Studio.CommandLineSceneLoad",
                        startupSubject,
                        0);
                }
            }

            Logger.LogInfo(
                "Koikatu Manager Bridge v" + PluginVersion +
                " is ready for " + _instanceName + ".");
            CaptureAndWrite();
        }

        private static string DetectInstanceName(string gameRoot)
        {
            // The manager writes the exact instance ID into this marker when it
            // installs or inspects the bridge. Using it makes snapshots match
            // any manager instance ID (legacy, hf4, pack-... or custom IDs)
            // instead of relying on the Legacy/HF4 folder heuristic below.
            string markerPath = Path.Combine(
                Path.Combine(
                    Path.Combine(
                        Path.Combine(Path.Combine(gameRoot, "BepInEx"), "cache"),
                        "KoikatuManager"),
                    "Bridge"),
                "instance-id.txt");
            try
            {
                if (File.Exists(markerPath))
                {
                    string marker = File.ReadAllText(
                        markerPath,
                        Encoding.UTF8).Trim();
                    if (marker.Length > 0 &&
                        marker.Length <= 64 &&
                        Regex.IsMatch(marker, "^[A-Za-z0-9._-]+$"))
                    {
                        return marker;
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            try
            {
                string versionPath = Path.Combine(gameRoot, "version");
                if (File.Exists(versionPath))
                {
                    string version = File.ReadAllText(versionPath, Encoding.UTF8);
                    if (version.IndexOf(
                            "HF Patch",
                            StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return "HF4";
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            return gameRoot.IndexOf(
                "HF Patch",
                StringComparison.OrdinalIgnoreCase) >= 0
                ? "HF4"
                : "Legacy";
        }

        private void InitializeStudioRescue()
        {
            Directory.CreateDirectory(_rescueRoot);
            Directory.CreateDirectory(_checkpointRoot);
            ArchiveUncleanSession();
            _sessionId = DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" +
                         Guid.NewGuid().ToString("N").Substring(0, 8);
            _rescueStatus = _rescueEnabled.Value ? "Protected" : "Disabled";
            WriteSession(false);
            WriteHeartbeat();
            Application.logMessageReceivedThreaded += OnUnityLog;
            ApplyRiskyOperationHooks();
            _nextPeriodicCheckpoint = Time.realtimeSinceStartup +
                                      GetPeriodicSeconds();
        }

        private void Update()
        {
            _heartbeatSequence++;
            if (_isStudio && Input.anyKey)
            {
                _sceneDirty = true;
            }

            if (Time.realtimeSinceStartup >= _nextHeartbeat)
            {
                _nextHeartbeat = Time.realtimeSinceStartup + 1f;
                if (_isStudio)
                {
                    UpdateOperationState();
                    WriteHeartbeat();
                }
            }

            if (Time.realtimeSinceStartup >= _nextCapture)
            {
                _nextCapture = Time.realtimeSinceStartup + 2f;
                CaptureAndWrite();
            }

            if (_isStudio &&
                _rescueEnabled.Value &&
                !_checkpointRunning &&
                String.IsNullOrEmpty(_activeOperation) &&
                Time.realtimeSinceStartup >= _nextPeriodicCheckpoint)
            {
                _nextPeriodicCheckpoint = Time.realtimeSinceStartup +
                                          GetPeriodicSeconds();
                if (_sceneDirty && GetStudioObjectCount() > 0)
                {
                    CreateEmergencyCheckpoint("periodic", null);
                }
            }

            if (!_commandRunning)
            {
                ProcessCommand();
            }
        }

        private void OnDestroy()
        {
            if (_isStudio)
            {
                Application.logMessageReceivedThreaded -= OnUnityLog;
                WriteSession(true);
            }

            _instance = null;
        }

        private float GetPeriodicSeconds()
        {
            int minutes = _periodicCheckpointMinutes.Value;
            if (minutes < 1)
            {
                minutes = 1;
            }
            if (minutes > 60)
            {
                minutes = 60;
            }
            return minutes * 60f;
        }

        private void ApplyRiskyOperationHooks()
        {
            try
            {
                _harmony = new Harmony(PluginGuid);
                MethodInfo prefix = typeof(BridgePlugin).GetMethod(
                    "RiskyOperationPrefix",
                    BindingFlags.NonPublic | BindingFlags.Static);
                HarmonyMethod prefixPatch = new HarmonyMethod(prefix);

                PatchMethod(
                    "Studio.OCIChar",
                    "ChangeChara",
                    new Type[] { typeof(string) },
                    prefixPatch);
                PatchMethod(
                    "Studio.OCICharFemale",
                    "ChangeChara",
                    new Type[] { typeof(string) },
                    prefixPatch);
                PatchMethod(
                    "Studio.OCICharMale",
                    "ChangeChara",
                    new Type[] { typeof(string) },
                    prefixPatch);
                PatchMethod(
                    "Studio.CharaList",
                    "LoadCharaFemale",
                    Type.EmptyTypes,
                    prefixPatch);
                PatchMethod(
                    "Studio.CharaList",
                    "LoadCharaMale",
                    Type.EmptyTypes,
                    prefixPatch);
                PatchMethod(
                    "Studio.Studio",
                    "LoadScene",
                    new Type[] { typeof(string) },
                    prefixPatch);
                PatchMethod(
                    "Studio.Studio",
                    "ImportScene",
                    new Type[] { typeof(string) },
                    prefixPatch);
                PatchMethod(
                    "Studio.SceneLoadScene",
                    "LoadScene",
                    new Type[] { typeof(string) },
                    prefixPatch);
                PatchMethod(
                    "Studio.SceneInfo",
                    "Load",
                    new Type[] { typeof(string) },
                    prefixPatch);
                PatchMethod(
                    "Studio.SceneInfo",
                    "Import",
                    new Type[] { typeof(string) },
                    prefixPatch);
                Logger.LogInfo("Studio rescue hooks installed.");
            }
            catch (Exception exception)
            {
                _rescueStatus = "HookFailed";
                Logger.LogWarning(
                    "Studio rescue hooks could not be installed: " +
                    exception.Message);
            }
        }

        private void PatchMethod(
            string typeName,
            string methodName,
            Type[] argumentTypes,
            HarmonyMethod prefix)
        {
            Type type = Type.GetType(typeName + ", Assembly-CSharp");
            if (type == null)
            {
                Logger.LogWarning("Rescue hook type was not found: " + typeName);
                return;
            }

            MethodInfo method = type.GetMethod(
                methodName,
                BindingFlags.Public |
                BindingFlags.NonPublic |
                BindingFlags.Instance |
                BindingFlags.Static,
                null,
                argumentTypes,
                null);
            if (method == null)
            {
                Logger.LogWarning(
                    "Rescue hook method was not found: " +
                    typeName + "." + methodName);
                return;
            }

            _harmony.Patch(method, prefix, null, null, null, null);
        }

        private static void RiskyOperationPrefix(
            MethodBase __originalMethod,
            object[] __args)
        {
            BridgePlugin plugin = _instance;
            if (plugin == null)
            {
                return;
            }

            string subject = FindOperationSubject(__args);
            plugin.BeginRiskyOperation(__originalMethod, subject);
        }

        private static string FindOperationSubject(object[] arguments)
        {
            if (arguments == null)
            {
                return null;
            }

            string fallback = null;
            int i;
            for (i = 0; i < arguments.Length; i++)
            {
                string value = arguments[i] as string;
                if (String.IsNullOrEmpty(value) && arguments[i] != null)
                {
                    string[] memberNames =
                    {
                        "path",
                        "filePath",
                        "scenePath",
                        "loadPath",
                        "selectPath"
                    };
                    int memberIndex;
                    for (memberIndex = 0;
                         memberIndex < memberNames.Length;
                         memberIndex++)
                    {
                        try
                        {
                            value = ReadMember(
                                arguments[i],
                                memberNames[memberIndex]) as string;
                        }
                        catch
                        {
                            value = null;
                        }
                        if (!String.IsNullOrEmpty(value))
                        {
                            break;
                        }
                    }
                }
                if (String.IsNullOrEmpty(value))
                {
                    continue;
                }

                value = value.Trim();
                if (value.EndsWith(
                        ".png",
                        StringComparison.OrdinalIgnoreCase))
                {
                    return value;
                }
                if (fallback == null)
                {
                    fallback = value;
                }
            }
            return fallback;
        }

        private static string FindCommandLineSubject()
        {
            try
            {
                string[] arguments = Environment.GetCommandLineArgs();
                int i;
                for (i = 0; i < arguments.Length; i++)
                {
                    string value = arguments[i];
                    if (!String.IsNullOrEmpty(value) &&
                        value.EndsWith(
                            ".png",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        return value.Trim().Trim('"');
                    }
                }
                return null;
            }
            catch
            {
                return null;
            }
        }

        private void BeginRiskyOperation(MethodBase method, string subject)
        {
            if (!_isStudio || !_rescueEnabled.Value || _checkpointRunning)
            {
                return;
            }

            string declaringName = method.DeclaringType == null
                ? "Studio"
                : method.DeclaringType.FullName;
            string operation = declaringName + "." + method.Name;
            bool isSceneLoad =
                method.Name.IndexOf(
                    "Scene",
                    StringComparison.OrdinalIgnoreCase) >= 0 ||
                declaringName.IndexOf(
                    "Scene",
                    StringComparison.OrdinalIgnoreCase) >= 0;
            bool shouldCheckpoint = isSceneLoad
                ? _checkpointBeforeSceneLoad.Value
                : _checkpointBeforeCharacterChange.Value;

            if (!String.IsNullOrEmpty(_activeOperation) &&
                _operationStartedAt.HasValue &&
                DateTimeOffset.Now - _operationStartedAt.Value <
                TimeSpan.FromSeconds(3))
            {
                if (!String.IsNullOrEmpty(subject))
                {
                    _activeSubject = subject;
                    if (isSceneLoad)
                    {
                        _lastSceneSubject = subject;
                    }
                }
                return;
            }

            if (shouldCheckpoint && GetStudioObjectCount() > 0)
            {
                CreateEmergencyCheckpoint(
                    isSceneLoad ? "before_scene_load" : "before_character_load",
                    subject);
            }

            _activeOperation = operation;
            _activeSubject = subject;
            _activeOperationIsSceneLoad = isSceneLoad;
            if (isSceneLoad && !String.IsNullOrEmpty(subject))
            {
                _lastSceneSubject = subject;
            }
            _operationStartedAt = DateTimeOffset.Now;
            _operationLastProgressAt = _operationStartedAt;
            _operationStartedFrame = Time.frameCount;
            _operationObjectCount = GetStudioObjectCount();
            _operationUsesResourceCount = false;
            _repeatedErrorCount = 0;
            _lastIncidentRepeatCount = 0;
            _rescueStatus = "Observing";
            _sceneDirty = true;
            WriteSession(false);
            WriteHeartbeat();
        }

        private void BeginObservedOperation(
            string operation,
            string subject,
            int resourceObjectCount)
        {
            if (!_isStudio ||
                !_rescueEnabled.Value ||
                !String.IsNullOrEmpty(_activeOperation))
            {
                return;
            }

            _activeOperation = operation;
            _activeSubject = subject;
            _activeOperationIsSceneLoad = true;
            _operationUsesResourceCount = true;
            if (!String.IsNullOrEmpty(subject))
            {
                _lastSceneSubject = subject;
            }
            _operationStartedAt = DateTimeOffset.Now;
            _operationLastProgressAt = _operationStartedAt;
            _operationStartedFrame = Time.frameCount;
            _operationObjectCount = resourceObjectCount;
            _repeatedErrorCount = 0;
            _lastIncidentRepeatCount = 0;
            _rescueStatus = "Observing";
            _sceneDirty = true;
            WriteSession(false);
            WriteHeartbeat();
        }

        private void ObserveResourceGrowth(
            int resourceObjectCount,
            int resourceTextureCount)
        {
            if (!_isStudio)
            {
                return;
            }

            if (_lastResourceObjectCount >= 0 &&
                String.IsNullOrEmpty(_activeOperation))
            {
                int objectGrowth =
                    resourceObjectCount - _lastResourceObjectCount;
                int textureGrowth =
                    resourceTextureCount - _lastResourceTextureCount;
                if (objectGrowth >= 250 || textureGrowth >= 80)
                {
                    BeginObservedOperation(
                        "Studio.ResourceGrowth",
                        _lastSceneSubject,
                        resourceObjectCount);
                }
            }
            else if (_operationUsesResourceCount &&
                     resourceObjectCount != _operationObjectCount)
            {
                _operationObjectCount = resourceObjectCount;
                _operationLastProgressAt = DateTimeOffset.Now;
                WriteSession(false);
            }

            _lastResourceObjectCount = resourceObjectCount;
            _lastResourceTextureCount = resourceTextureCount;
        }

        private void UpdateOperationState()
        {
            if (String.IsNullOrEmpty(_activeOperation) ||
                !_operationStartedAt.HasValue)
            {
                return;
            }

            TimeSpan elapsed = DateTimeOffset.Now - _operationStartedAt.Value;
            int objectCount = _operationUsesResourceCount
                ? _lastResourceObjectCount
                : GetStudioObjectCount();
            if (objectCount != _operationObjectCount)
            {
                _operationObjectCount = objectCount;
                _operationLastProgressAt = DateTimeOffset.Now;
                WriteSession(false);
            }
            int threshold = _repeatedErrorThreshold.Value;
            if (threshold < 3)
            {
                threshold = 3;
            }

            if (_repeatedErrorCount >= threshold)
            {
                _rescueStatus = "Suspected";
                if (_repeatedErrorCount > _lastIncidentRepeatCount)
                {
                    WriteIncident("RepeatedError");
                    _lastIncidentRepeatCount = _repeatedErrorCount + threshold;
                }
                return;
            }

            TimeSpan progressIdle = _operationLastProgressAt.HasValue
                ? DateTimeOffset.Now - _operationLastProgressAt.Value
                : elapsed;
            if (elapsed > TimeSpan.FromMinutes(20) ||
                (elapsed > TimeSpan.FromMinutes(2) &&
                 progressIdle > TimeSpan.FromSeconds(90) &&
                 Time.frameCount - _operationStartedFrame > 300 &&
                 DateTimeOffset.Now - _lastErrorAt >
                 TimeSpan.FromSeconds(10)))
            {
                _activeOperation = null;
                _activeSubject = null;
                _operationStartedAt = null;
                _operationLastProgressAt = null;
                _operationObjectCount = 0;
                _activeOperationIsSceneLoad = false;
                _operationUsesResourceCount = false;
                _repeatedErrorCount = 0;
                _rescueStatus = "Protected";
                WriteSession(false);
            }
        }

        private bool CreateEmergencyCheckpoint(string reason, string subject)
        {
            if (!_isStudio ||
                !_rescueEnabled.Value ||
                _checkpointRunning)
            {
                return false;
            }

            _checkpointRunning = true;
            string previousStatus = _rescueStatus;
            _rescueStatus = "Checkpointing";
            try
            {
                object studio = GetStudioInstance();
                if (studio == null)
                {
                    _rescueStatus = "StudioNotReady";
                    return false;
                }

                IDictionary objects = ReadMember(studio, "dicObjectCtrl") as IDictionary;
                if (objects == null)
                {
                    throw new InvalidOperationException(
                        "Studio object collection is not ready.");
                }

                foreach (DictionaryEntry entry in objects)
                {
                    object value = entry.Value;
                    if (value == null)
                    {
                        continue;
                    }

                    MethodInfo preprocessing = value.GetType().GetMethod(
                        "OnSavePreprocessing",
                        BindingFlags.Public |
                        BindingFlags.NonPublic |
                        BindingFlags.Instance,
                        null,
                        Type.EmptyTypes,
                        null);
                    if (preprocessing != null)
                    {
                        preprocessing.Invoke(value, null);
                    }
                }

                object sceneInfo = ReadMember(studio, "sceneInfo");
                object cameraController = ReadMember(studio, "cameraCtrl");
                if (sceneInfo == null || cameraController == null)
                {
                    throw new InvalidOperationException(
                        "Studio scene or camera controller is not ready.");
                }

                MethodInfo export = cameraController.GetType().GetMethod(
                    "Export",
                    BindingFlags.Public |
                    BindingFlags.NonPublic |
                    BindingFlags.Instance,
                    null,
                    Type.EmptyTypes,
                    null);
                if (export != null)
                {
                    WriteMember(
                        sceneInfo,
                        "cameraSaveData",
                        export.Invoke(cameraController, null));
                }

                string safeReason = SanitizeName(reason);
                string fileName = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") +
                                  "_" + safeReason + ".png";
                string path = Path.Combine(_checkpointRoot, fileName);
                MethodInfo save = sceneInfo.GetType().GetMethod(
                    "Save",
                    BindingFlags.Public |
                    BindingFlags.NonPublic |
                    BindingFlags.Instance,
                    null,
                    new Type[] { typeof(string) },
                    null);
                if (save == null)
                {
                    throw new MissingMethodException(
                        sceneInfo.GetType().FullName,
                        "Save(string)");
                }

                save.Invoke(sceneInfo, new object[] { path });
                FileInfo checkpoint = new FileInfo(path);
                if (!checkpoint.Exists || checkpoint.Length < 1024)
                {
                    throw new IOException(
                        "Studio returned without creating a valid checkpoint.");
                }

                _lastCheckpointPath = path;
                _lastCheckpointAt = DateTimeOffset.Now;
                _sceneDirty = false;
                _rescueStatus = String.IsNullOrEmpty(_activeOperation)
                    ? "Protected"
                    : previousStatus;
                WriteCheckpointMetadata(path, reason, subject);
                WriteSession(false);
                Logger.LogInfo(
                    "Studio rescue checkpoint created: " + path);
                return true;
            }
            catch (Exception exception)
            {
                _rescueStatus = "CheckpointFailed";
                Logger.LogError(
                    "Studio rescue checkpoint failed: " +
                    UnwrapException(exception).Message);
                WriteIncident("CheckpointFailed");
                return false;
            }
            finally
            {
                _checkpointRunning = false;
                _nextPeriodicCheckpoint = Time.realtimeSinceStartup +
                                          GetPeriodicSeconds();
                WriteHeartbeat();
            }
        }

        private void ProcessCommand()
        {
            string commandPath = Path.Combine(
                _bridgeRoot,
                "command-" +
                Process.GetCurrentProcess().ProcessName +
                ".json");
            if (!File.Exists(commandPath))
            {
                // Legacy shared command file: keep it working for older managers.
                commandPath = Path.Combine(_bridgeRoot, "command.json");
            }
            if (!File.Exists(commandPath))
            {
                return;
            }

            _commandRunning = true;
            try
            {
                string command = File.ReadAllText(commandPath, Encoding.UTF8);
                File.Delete(commandPath);
                if (command.IndexOf(
                        "CreateRescueCheckpoint",
                        StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (!_isStudio)
                    {
                        Logger.LogWarning(
                            "A rescue checkpoint is only available in CharaStudio.");
                    }
                    else
                    {
                        CreateEmergencyCheckpoint("manual", null);
                    }
                }
                else if (command.IndexOf(
                             "CollectGarbage",
                             StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    Logger.LogInfo(
                        "Koikatu Manager requested managed garbage collection.");
                }
                else if (command.IndexOf(
                             "AutoCleanup",
                             StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    Resources.UnloadUnusedAssets();
                    Logger.LogInfo(
                        "Koikatu Manager requested automatic memory cleanup " +
                        "(managed GC + unused assets).");
                }
                else if (command.IndexOf(
                             "UnloadUnusedAssets",
                             StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Resources.UnloadUnusedAssets();
                    Logger.LogInfo(
                        "Koikatu Manager requested unloading unused assets.");
                }

                CaptureAndWrite();
            }
            catch (Exception exception)
            {
                Logger.LogWarning(
                    "Bridge command failed: " + exception.Message);
            }
            finally
            {
                _commandRunning = false;
            }
        }

        private void CaptureAndWrite()
        {
            try
            {
                UnityEngine.Object[] renderers = Resources.FindObjectsOfTypeAll(
                    typeof(Renderer));
                UnityEngine.Object[] materials = Resources.FindObjectsOfTypeAll(
                    typeof(Material));
                UnityEngine.Object[] shaders = Resources.FindObjectsOfTypeAll(
                    typeof(Shader));
                UnityEngine.Object[] textures = Resources.FindObjectsOfTypeAll(
                    typeof(Texture));
                UnityEngine.Object[] gameObjects = Resources.FindObjectsOfTypeAll(
                    typeof(GameObject));

                int resourceObjectCount =
                    gameObjects == null ? 0 : gameObjects.Length;
                int resourceTextureCount =
                    textures == null ? 0 : textures.Length;
                ObserveResourceGrowth(
                    resourceObjectCount,
                    resourceTextureCount);
                long textureBytes = EstimateTextureBytes(textures);
                int characterCount = CountCharacters(gameObjects);
                int selectedCount = GetSelectedObjectCount();
                string scenePath = TryGetStudioScenePath();
                string processName = Process.GetCurrentProcess().ProcessName;

                StringBuilder json = new StringBuilder(1536);
                json.Append('{');
                AppendNumber(json, "schemaVersion", 3);
                AppendString(json, "bridgeVersion", PluginVersion);
                AppendString(json, "instance", _instanceName);
                AppendString(json, "capturedAt", DateTimeOffset.Now.ToString("o"));
                AppendString(json, "processName", processName);
                AppendNumber(json, "processId", Process.GetCurrentProcess().Id);
                AppendString(
                    json,
                    "activeUnityScene",
#pragma warning disable 0618
                    Application.loadedLevelName ?? String.Empty);
#pragma warning restore 0618
                AppendNullableString(json, "studioScenePath", scenePath);
                AppendNumber(
                    json,
                    "characterCount",
                    characterCount);
                AppendNumber(
                    json,
                    "objectCount",
                    resourceObjectCount);
                AppendNumber(
                    json,
                    "rendererCount",
                    renderers == null ? 0 : renderers.Length);
                AppendNumber(
                    json,
                    "materialCount",
                    materials == null ? 0 : materials.Length);
                AppendNumber(
                    json,
                    "shaderCount",
                    shaders == null ? 0 : shaders.Length);
                AppendNumber(
                    json,
                    "textureCount",
                    resourceTextureCount);
                AppendNumber(json, "textureMemoryBytes", textureBytes);
                AppendNumber(
                    json,
                    "managedMemoryBytes",
                    GC.GetTotalMemory(false));
                AppendNumber(
                    json,
                    "unityAllocatedBytes",
                    GetUnityAllocatedMemory());
                AppendNumber(json, "selectedObjectCount", selectedCount);
                AppendString(json, "status", "Running");
                AppendNumber(json, "heartbeatSequence", _heartbeatSequence);
                AppendNullableString(
                    json,
                    "activeOperation",
                    _activeOperation);
                AppendNullableString(
                    json,
                    "operationStartedAt",
                    _operationStartedAt.HasValue
                        ? _operationStartedAt.Value.ToString("o")
                        : null);
                AppendNullableString(
                    json,
                    "activeSubject",
                    _activeSubject);
                AppendNullableString(
                    json,
                    "lastSceneSubject",
                    _lastSceneSubject);
                AppendNumber(
                    json,
                    "operationObjectCount",
                    _operationObjectCount);
                AppendNullableString(
                    json,
                    "operationLastProgressAt",
                    _operationLastProgressAt.HasValue
                        ? _operationLastProgressAt.Value.ToString("o")
                        : null);
                AppendNumber(
                    json,
                    "repeatedErrorCount",
                    _repeatedErrorCount);
                AppendNullableString(
                    json,
                    "lastCheckpointPath",
                    _lastCheckpointPath);
                AppendNullableString(
                    json,
                    "lastCheckpointAt",
                    _lastCheckpointAt.HasValue
                        ? _lastCheckpointAt.Value.ToString("o")
                        : null);
                AppendString(
                    json,
                    "rescueStatus",
                    _isStudio ? _rescueStatus : "NotStudio",
                    false);
                json.Append('}');

                WriteAtomic(
                    Path.Combine(_bridgeRoot, "snapshot.json"),
                    json.ToString());
                WriteAtomic(
                    Path.Combine(
                        _bridgeRoot,
                        "snapshot-" +
                        Process.GetCurrentProcess().ProcessName +
                        ".json"),
                    json.ToString());
            }
            catch (Exception exception)
            {
                Logger.LogDebug(
                    "Bridge snapshot failed: " + exception.Message);
            }
        }

        private void WriteHeartbeat()
        {
            try
            {
                StringBuilder json = new StringBuilder(512);
                json.Append('{');
                AppendNumber(json, "schemaVersion", 1);
                AppendString(json, "sessionId", _sessionId);
                AppendString(json, "instance", _instanceName);
                AppendString(
                    json,
                    "capturedAt",
                    DateTimeOffset.Now.ToString("o"));
                AppendNumber(json, "sequence", _heartbeatSequence);
                AppendString(json, "status", _rescueStatus);
                AppendNullableString(
                    json,
                    "activeOperation",
                    _activeOperation);
                AppendNullableString(
                    json,
                    "operationStartedAt",
                    _operationStartedAt.HasValue
                        ? _operationStartedAt.Value.ToString("o")
                        : null);
                AppendNullableString(
                    json,
                    "activeSubject",
                    _activeSubject);
                AppendNumber(
                    json,
                    "operationObjectCount",
                    _operationObjectCount);
                AppendNullableString(
                    json,
                    "operationLastProgressAt",
                    _operationLastProgressAt.HasValue
                        ? _operationLastProgressAt.Value.ToString("o")
                        : null);
                AppendNumber(
                    json,
                    "repeatedErrorCount",
                    _repeatedErrorCount);
                AppendNullableString(
                    json,
                    "lastCheckpointPath",
                    _lastCheckpointPath,
                    false);
                json.Append('}');
                WriteAtomic(
                    Path.Combine(_rescueRoot, "heartbeat.json"),
                    json.ToString());
            }
            catch (Exception exception)
            {
                Logger.LogDebug(
                    "Rescue heartbeat failed: " + exception.Message);
            }
        }

        private void WriteSession(bool completed)
        {
            try
            {
                StringBuilder json = new StringBuilder(640);
                json.Append('{');
                AppendNumber(json, "schemaVersion", 1);
                AppendString(json, "sessionId", _sessionId);
                AppendString(json, "instance", _instanceName);
                AppendString(
                    json,
                    "updatedAt",
                    DateTimeOffset.Now.ToString("o"));
                AppendNumber(
                    json,
                    "processId",
                    Process.GetCurrentProcess().Id);
                AppendBoolean(json, "completed", completed);
                AppendString(json, "status", _rescueStatus);
                AppendNullableString(
                    json,
                    "activeOperation",
                    _activeOperation);
                AppendNullableString(
                    json,
                    "activeSubject",
                    _activeSubject);
                AppendNullableString(
                    json,
                    "lastSceneSubject",
                    _lastSceneSubject);
                AppendNumber(
                    json,
                    "operationObjectCount",
                    _operationObjectCount);
                AppendNullableString(
                    json,
                    "operationLastProgressAt",
                    _operationLastProgressAt.HasValue
                        ? _operationLastProgressAt.Value.ToString("o")
                        : null);
                AppendNullableString(
                    json,
                    "lastCheckpointPath",
                    _lastCheckpointPath,
                    false);
                json.Append('}');
                WriteAtomic(
                    Path.Combine(_rescueRoot, "session.json"),
                    json.ToString());
            }
            catch (Exception exception)
            {
                Logger.LogDebug(
                    "Rescue session marker failed: " + exception.Message);
            }
        }

        private void ArchiveUncleanSession()
        {
            try
            {
                string sessionPath = Path.Combine(_rescueRoot, "session.json");
                if (!File.Exists(sessionPath))
                {
                    return;
                }

                string content = File.ReadAllText(sessionPath, Encoding.UTF8);
                if (content.IndexOf(
                        "\"completed\":false",
                        StringComparison.OrdinalIgnoreCase) < 0)
                {
                    return;
                }

                string incidentRoot = Path.Combine(_rescueRoot, "Incidents");
                Directory.CreateDirectory(incidentRoot);
                string target = Path.Combine(
                    incidentRoot,
                    DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") +
                    "_unclean-session.json");
                File.Copy(sessionPath, target, false);
            }
            catch (Exception exception)
            {
                Logger.LogDebug(
                    "Previous rescue session could not be archived: " +
                    exception.Message);
            }
        }

        private void WriteCheckpointMetadata(
            string checkpointPath,
            string reason,
            string subject)
        {
            try
            {
                StringBuilder json = new StringBuilder(512);
                json.Append('{');
                AppendNumber(json, "schemaVersion", 1);
                AppendString(json, "instance", _instanceName);
                AppendString(
                    json,
                    "createdAt",
                    DateTimeOffset.Now.ToString("o"));
                AppendString(json, "reason", reason);
                AppendNullableString(json, "subject", subject);
                AppendString(
                    json,
                    "checkpointPath",
                    checkpointPath,
                    false);
                json.Append('}');
                WriteAtomic(
                    Path.ChangeExtension(checkpointPath, ".rescue.json"),
                    json.ToString());
            }
            catch (Exception exception)
            {
                Logger.LogDebug(
                    "Checkpoint metadata failed: " + exception.Message);
            }
        }

        private void OnUnityLog(
            string condition,
            string stackTrace,
            LogType type)
        {
            if (type != LogType.Error &&
                type != LogType.Exception &&
                type != LogType.Assert)
            {
                return;
            }

            try
            {
                string evidence = (condition ?? String.Empty) +
                                  Environment.NewLine +
                                  (stackTrace ?? String.Empty);
                string signature = NormalizeSignature(evidence);
                DateTimeOffset now = DateTimeOffset.Now;
                lock (_logGate)
                {
                    _recentErrors.Enqueue(
                        now.ToString("o") + " " + evidence);
                    while (_recentErrors.Count > 200)
                    {
                        _recentErrors.Dequeue();
                    }

                    if (signature == _lastErrorSignature &&
                        now - _lastErrorAt < TimeSpan.FromSeconds(10))
                    {
                        _repeatedErrorCount++;
                    }
                    else
                    {
                        _lastErrorSignature = signature;
                        _repeatedErrorCount = 1;
                    }
                    _lastErrorAt = now;
                }
            }
            catch
            {
            }
        }

        private void WriteIncident(string kind)
        {
            try
            {
                string incidentRoot = Path.Combine(_rescueRoot, "Incidents");
                Directory.CreateDirectory(incidentRoot);
                string path = Path.Combine(
                    incidentRoot,
                    DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") +
                    "_" + SanitizeName(kind) + ".json");
                string[] errors;
                lock (_logGate)
                {
                    errors = _recentErrors.ToArray();
                }

                StringBuilder json = new StringBuilder(8192);
                json.Append('{');
                AppendNumber(json, "schemaVersion", 1);
                AppendString(json, "incidentId", Guid.NewGuid().ToString("N"));
                AppendString(json, "instance", _instanceName);
                AppendString(
                    json,
                    "capturedAt",
                    DateTimeOffset.Now.ToString("o"));
                AppendString(json, "kind", kind);
                AppendString(json, "status", _rescueStatus);
                AppendNullableString(
                    json,
                    "activeOperation",
                    _activeOperation);
                AppendNullableString(
                    json,
                    "activeSubject",
                    _activeSubject);
                AppendNullableString(
                    json,
                    "lastSceneSubject",
                    _lastSceneSubject);
                AppendNumber(
                    json,
                    "operationObjectCount",
                    _operationObjectCount);
                AppendNullableString(
                    json,
                    "operationLastProgressAt",
                    _operationLastProgressAt.HasValue
                        ? _operationLastProgressAt.Value.ToString("o")
                        : null);
                AppendNumber(
                    json,
                    "repeatedErrorCount",
                    _repeatedErrorCount);
                AppendNullableString(
                    json,
                    "lastCheckpointPath",
                    _lastCheckpointPath);
                json.Append("\"errors\":[");
                int i;
                for (i = 0; i < errors.Length; i++)
                {
                    if (i > 0)
                    {
                        json.Append(',');
                    }
                    json.Append('"').Append(Escape(errors[i])).Append('"');
                }
                json.Append("]}");
                WriteAtomic(path, json.ToString());
            }
            catch (Exception exception)
            {
                Logger.LogDebug(
                    "Incident evidence failed: " + exception.Message);
            }
        }

        private static string NormalizeSignature(string value)
        {
            if (String.IsNullOrEmpty(value))
            {
                return String.Empty;
            }

            string normalized = value.ToLowerInvariant();
            normalized = Regex.Replace(normalized, @"0x[0-9a-f]+", "0x#");
            normalized = Regex.Replace(normalized, @"\d+", "#");
            normalized = Regex.Replace(normalized, @"\s+", " ").Trim();
            return normalized.Length > 512
                ? normalized.Substring(0, 512)
                : normalized;
        }

        private static Exception UnwrapException(Exception exception)
        {
            TargetInvocationException invocation =
                exception as TargetInvocationException;
            return invocation != null && invocation.InnerException != null
                ? invocation.InnerException
                : exception;
        }

        private static string SanitizeName(string value)
        {
            if (String.IsNullOrEmpty(value))
            {
                return "checkpoint";
            }

            char[] invalid = Path.GetInvalidFileNameChars();
            StringBuilder result = new StringBuilder(value.Length);
            int i;
            for (i = 0; i < value.Length; i++)
            {
                char character = value[i];
                result.Append(Array.IndexOf(invalid, character) >= 0
                    ? '_'
                    : character);
            }
            return result.ToString();
        }

        private static object GetStudioInstance()
        {
            Type studioType = Type.GetType("Studio.Studio, Assembly-CSharp");
            if (studioType == null)
            {
                return null;
            }

            PropertyInfo instanceProperty = studioType.GetProperty(
                "Instance",
                BindingFlags.Public |
                BindingFlags.Static |
                BindingFlags.FlattenHierarchy);
            return instanceProperty == null
                ? null
                : instanceProperty.GetValue(null, null);
        }

        private static int GetStudioObjectCount()
        {
            try
            {
                object studio = GetStudioInstance();
                IDictionary objects = studio == null
                    ? null
                    : ReadMember(studio, "dicObjectCtrl") as IDictionary;
                return objects == null ? 0 : objects.Count;
            }
            catch
            {
                return 0;
            }
        }

        private static long EstimateTextureBytes(UnityEngine.Object[] textures)
        {
            if (textures == null)
            {
                return 0;
            }

            long total = 0;
            int i;
            for (i = 0; i < textures.Length; i++)
            {
                Texture texture = textures[i] as Texture;
                if (texture == null)
                {
                    continue;
                }

                try
                {
                    total += (long)texture.width * texture.height * 4L;
                }
                catch
                {
                }
            }

            return total;
        }

        private static int CountCharacters(UnityEngine.Object[] gameObjects)
        {
            if (gameObjects == null)
            {
                return 0;
            }

            int count = 0;
            int i;
            for (i = 0; i < gameObjects.Length; i++)
            {
                GameObject item = gameObjects[i] as GameObject;
                if (item == null)
                {
                    continue;
                }

                string name = item.name ?? String.Empty;
                if (name.StartsWith(
                        "chaF_",
                        StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith(
                        "chaM_",
                        StringComparison.OrdinalIgnoreCase))
                {
                    count++;
                }
            }

            return count;
        }

        private static int GetSelectedObjectCount()
        {
            try
            {
                object studio = GetStudioInstance();
                if (studio == null)
                {
                    return 0;
                }

                object tree = ReadMember(studio, "treeNodeCtrl");
                object selected = tree == null
                    ? null
                    : ReadMember(tree, "selectNodes");
                ICollection collection = selected as ICollection;
                return collection == null ? 0 : collection.Count;
            }
            catch
            {
                return 0;
            }
        }

        private string TryGetStudioScenePath()
        {
            try
            {
                object studio = GetStudioInstance();
                if (studio == null)
                {
                    return null;
                }

                string[] names =
                {
                    "scenePath",
                    "loadScenePath",
                    "currentScenePath",
                    "saveScenePath"
                };
                int i;
                for (i = 0; i < names.Length; i++)
                {
                    object value = ReadMember(studio, names[i]);
                    string path = value as string;
                    if (!String.IsNullOrEmpty(path))
                    {
                        return path;
                    }
                }
            }
            catch
            {
            }

            if (_activeOperationIsSceneLoad &&
                !String.IsNullOrEmpty(_activeSubject))
            {
                return _activeSubject;
            }
            return _lastSceneSubject;
        }

        private static object ReadMember(object target, string name)
        {
            BindingFlags flags = BindingFlags.Public |
                                 BindingFlags.NonPublic |
                                 BindingFlags.Instance |
                                 BindingFlags.Static;
            Type type = target.GetType();
            FieldInfo field = type.GetField(name, flags);
            if (field != null)
            {
                return field.GetValue(target);
            }

            PropertyInfo property = type.GetProperty(name, flags);
            return property == null
                ? null
                : property.GetValue(target, null);
        }

        private static void WriteMember(
            object target,
            string name,
            object value)
        {
            BindingFlags flags = BindingFlags.Public |
                                 BindingFlags.NonPublic |
                                 BindingFlags.Instance |
                                 BindingFlags.Static;
            Type type = target.GetType();
            FieldInfo field = type.GetField(name, flags);
            if (field != null)
            {
                field.SetValue(target, value);
                return;
            }

            PropertyInfo property = type.GetProperty(name, flags);
            if (property != null && property.CanWrite)
            {
                property.SetValue(target, value, null);
                return;
            }

            throw new MissingMemberException(type.FullName, name);
        }

        private static long GetUnityAllocatedMemory()
        {
            try
            {
                Type profilerType = Type.GetType(
                    "UnityEngine.Profiling.Profiler, UnityEngine");
                if (profilerType == null)
                {
                    return 0;
                }

                MethodInfo method = profilerType.GetMethod(
                    "GetTotalAllocatedMemoryLong",
                    BindingFlags.Public | BindingFlags.Static);
                if (method == null)
                {
                    return 0;
                }

                return Convert.ToInt64(method.Invoke(null, null));
            }
            catch
            {
                return 0;
            }
        }

        private static void WriteAtomic(string path, string content)
        {
            string temporaryPath = path + ".tmp";
            File.WriteAllText(
                temporaryPath,
                content,
                new UTF8Encoding(false));
            if (File.Exists(path))
            {
                File.Replace(temporaryPath, path, null);
            }
            else
            {
                File.Move(temporaryPath, path);
            }
        }

        private static void AppendString(
            StringBuilder json,
            string name,
            string value)
        {
            AppendString(json, name, value, true);
        }

        private static void AppendString(
            StringBuilder json,
            string name,
            string value,
            bool comma)
        {
            json.Append('"').Append(name).Append("\":\"");
            json.Append(Escape(value));
            json.Append('"');
            if (comma)
            {
                json.Append(',');
            }
        }

        private static void AppendNullableString(
            StringBuilder json,
            string name,
            string value)
        {
            AppendNullableString(json, name, value, true);
        }

        private static void AppendNullableString(
            StringBuilder json,
            string name,
            string value,
            bool comma)
        {
            json.Append('"').Append(name).Append("\":");
            if (String.IsNullOrEmpty(value))
            {
                json.Append("null");
            }
            else
            {
                json.Append('"').Append(Escape(value)).Append('"');
            }
            if (comma)
            {
                json.Append(',');
            }
        }

        private static void AppendBoolean(
            StringBuilder json,
            string name,
            bool value)
        {
            json.Append('"').Append(name).Append("\":");
            json.Append(value ? "true" : "false");
            json.Append(',');
        }

        private static void AppendNumber(
            StringBuilder json,
            string name,
            long value)
        {
            json.Append('"').Append(name).Append("\":");
            json.Append(value);
            json.Append(',');
        }

        private static string Escape(string value)
        {
            if (value == null)
            {
                return String.Empty;
            }

            return value
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\r", "\\r")
                .Replace("\n", "\\n");
        }
    }
}
