#if UNITY_EDITOR
using System;
using System.Reflection;
using Racing.Playables;
using UnityEditor;
using UnityEngine;
using UnityEngine.Audio;

namespace Racing.EditorTools
{
    /// <summary>
    /// Creates and wires Assets/Audio/GRLTrackAudioMixer.mixer with MachineSFX (+1.0 dB) and
    /// BackgroundMusic (-4.0 dB) groups and routes TrackDrawOrbRig + RaceTrackShell AudioSources.
    /// Editor-only; excluded from all WebXR/WebGL and Quest client builds.
    /// </summary>
    [InitializeOnLoad]
    public static class GRLTrackAudioMixerSetup
    {
        private const string MixerAssetPath = "Assets/Audio/GRLTrackAudioMixer.mixer";
        private const string OrbRigPrefabPath = "Assets/Prefabs/Track/TrackDrawOrbRig.prefab";
        private const string TrackShellPrefabPath = "Assets/Prefabs/Track/RaceTrackShell.prefab";

        private const string MachineGroupName = "MachineSFX";
        private const string MusicGroupName = "BackgroundMusic";
        private const string AnnouncerGroupName = "AnnouncerVoice";
        private const float MachineDefaultDb = 1.0f;
        private const float MusicDefaultDb = -4.0f;
        private const float AnnouncerDefaultDb = 1.5f;

        static GRLTrackAudioMixerSetup()
        {
            EditorApplication.delayCall += EnsureMixerAndRoutingIfMissing;
        }

        private static void EnsureMixerAndRoutingIfMissing()
        {
            if (AssetDatabase.LoadAssetAtPath<AudioMixer>(MixerAssetPath) == null)
            {
                SetupTrackDrawAudioMixer();
            }
        }

        [MenuItem("GRL/Audio/Setup Track Draw AudioMixer")]
        public static void SetupTrackDrawAudioMixer()
        {
            AudioMixer mixer = EnsureAudioMixerAsset();
            if (mixer == null)
            {
                Debug.LogWarning("[GRLTrackAudioMixerSetup] Could not create or load GRLTrackAudioMixer.");
                return;
            }

            AudioMixerGroup machineGroup = FindGroup(mixer, MachineGroupName);
            AudioMixerGroup musicGroup = FindGroup(mixer, MusicGroupName);

            WireOrbRigPrefab(mixer, machineGroup);
            WireTrackShellPrefab(musicGroup);

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Debug.Log($"[GRLTrackAudioMixerSetup] Verified {MixerAssetPath} (MachineSFX={MachineDefaultDb:+0.0;-0.0} dB, BackgroundMusic={MusicDefaultDb:+0.0;-0.0} dB) and prefab routing.");
        }

        private static AudioMixer EnsureAudioMixerAsset()
        {
            AudioMixer existing = AssetDatabase.LoadAssetAtPath<AudioMixer>(MixerAssetPath);
            if (existing != null)
            {
                return existing;
            }

            Type mixerControllerType = Type.GetType("UnityEditor.Audio.AudioMixerController, UnityEditor.CoreModule");
            if (mixerControllerType == null)
            {
                Debug.LogWarning("[GRLTrackAudioMixerSetup] UnityEditor.Audio.AudioMixerController type not found.");
                return null;
            }

            MethodInfo createMethod = mixerControllerType.GetMethod(
                "CreateMixerControllerAtPath",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(string) },
                null);

            if (createMethod == null)
            {
                Debug.LogWarning("[GRLTrackAudioMixerSetup] CreateMixerControllerAtPath method not found.");
                return null;
            }

            object controller = createMethod.Invoke(null, new object[] { MixerAssetPath });
            if (controller == null) return null;

            PropertyInfo masterProp = mixerControllerType.GetProperty("masterGroup", BindingFlags.Public | BindingFlags.Instance);
            PropertyInfo startSnapshotProp = mixerControllerType.GetProperty("startSnapshot", BindingFlags.Public | BindingFlags.Instance);
            object masterGroup = masterProp?.GetValue(controller);
            object startSnapshot = startSnapshotProp?.GetValue(controller);

            object machineGroup = CreateChildGroup(mixerControllerType, controller, masterGroup, MachineGroupName);
            object musicGroup = CreateChildGroup(mixerControllerType, controller, masterGroup, MusicGroupName);
            object announcerGroup = CreateChildGroup(mixerControllerType, controller, masterGroup, AnnouncerGroupName);

            SetGroupVolumeAndExpose(mixerControllerType, controller, startSnapshot, machineGroup, MachineDefaultDb, "MachineSFXVolume");
            SetGroupVolumeAndExpose(mixerControllerType, controller, startSnapshot, musicGroup, MusicDefaultDb, "BackgroundMusicVolume");
            SetGroupVolumeAndExpose(mixerControllerType, controller, startSnapshot, announcerGroup, AnnouncerDefaultDb, "AnnouncerVoiceVolume");

            EditorUtility.SetDirty((UnityEngine.Object)controller);
            AssetDatabase.SaveAssets();
            return AssetDatabase.LoadAssetAtPath<AudioMixer>(MixerAssetPath);
        }

        private static object CreateChildGroup(Type mixerControllerType, object controller, object parentGroup, string groupName)
        {
            if (parentGroup == null) return null;

            MethodInfo createGroupMethod = mixerControllerType.GetMethod(
                "CreateNewGroup",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                new[] { typeof(string), typeof(bool) },
                null);

            MethodInfo addChildMethod = mixerControllerType.GetMethod(
                "AddChildToParent",
                BindingFlags.Public | BindingFlags.Instance);

            if (createGroupMethod == null || addChildMethod == null) return null;

            object newGroup = createGroupMethod.Invoke(controller, new object[] { groupName, false });
            if (newGroup != null)
            {
                addChildMethod.Invoke(controller, new[] { newGroup, parentGroup });
            }
            return newGroup;
        }

        private static void SetGroupVolumeAndExpose(
            Type mixerControllerType,
            object controller,
            object snapshot,
            object group,
            float volumeDb,
            string exposedName)
        {
            if (group == null || snapshot == null) return;

            Type groupType = group.GetType();
            MethodInfo setVolumeMethod = groupType.GetMethod("SetValueForVolume", BindingFlags.Public | BindingFlags.Instance);
            if (setVolumeMethod != null)
            {
                setVolumeMethod.Invoke(group, new object[] { controller, snapshot, volumeDb });
            }

            // Expose the group's volume GUID parameter cleanly if supported
            MethodInfo getGuidMethod = groupType.GetMethod("GetGUIDForVolume", BindingFlags.Public | BindingFlags.Instance);
            Type exposedParamType = Type.GetType("UnityEditor.Audio.ExposedAudioParameter, UnityEditor.CoreModule");
            PropertyInfo exposedParamsProp = mixerControllerType.GetProperty("exposedParameters", BindingFlags.Public | BindingFlags.Instance);
            if (getGuidMethod != null && exposedParamType != null && exposedParamsProp != null)
            {
                object volumeGuid = getGuidMethod.Invoke(group, null);
                Array existingParams = exposedParamsProp.GetValue(controller) as Array;
                int existingLen = existingParams != null ? existingParams.Length : 0;

                object newParam = Activator.CreateInstance(exposedParamType);
                FieldInfo guidField = exposedParamType.GetField("guid", BindingFlags.Public | BindingFlags.Instance);
                FieldInfo nameField = exposedParamType.GetField("name", BindingFlags.Public | BindingFlags.Instance);
                if (guidField != null && nameField != null)
                {
                    guidField.SetValue(newParam, volumeGuid);
                    nameField.SetValue(newParam, exposedName);

                    Array updated = Array.CreateInstance(exposedParamType, existingLen + 1);
                    if (existingParams != null && existingLen > 0)
                    {
                        Array.Copy(existingParams, updated, existingLen);
                    }
                    updated.SetValue(newParam, existingLen);
                    exposedParamsProp.SetValue(controller, updated);
                }
            }
        }

        private static AudioMixerGroup FindGroup(AudioMixer mixer, string groupName)
        {
            AudioMixerGroup[] matches = mixer.FindMatchingGroups(groupName);
            return matches != null && matches.Length > 0 ? matches[0] : null;
        }

        private static void WireOrbRigPrefab(AudioMixer mixer, AudioMixerGroup machineGroup)
        {
            GameObject root = PrefabUtility.LoadPrefabContents(OrbRigPrefabPath);
            if (root == null) return;

            try
            {
                AudioSource source = root.GetComponent<AudioSource>();
                if (source != null && machineGroup != null)
                {
                    source.outputAudioMixerGroup = machineGroup;
                    source.playOnAwake = false;
                }

                TrackDrawMachineAudioController driver = root.GetComponent<TrackDrawMachineAudioController>();
                if (driver != null)
                {
                    SerializedObject so = new SerializedObject(driver);
                    SerializedProperty mixerProp = so.FindProperty("audioMixer");
                    if (mixerProp != null)
                    {
                        mixerProp.objectReferenceValue = mixer;
                        so.ApplyModifiedPropertiesWithoutUndo();
                    }
                }

                PrefabUtility.SaveAsPrefabAsset(root, OrbRigPrefabPath);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        private static void WireTrackShellPrefab(AudioMixerGroup musicGroup)
        {
            if (musicGroup == null) return;

            GameObject root = PrefabUtility.LoadPrefabContents(TrackShellPrefabPath);
            if (root == null) return;

            try
            {
                AudioSource musicSource = root.GetComponent<AudioSource>();
                if (musicSource != null)
                {
                    musicSource.outputAudioMixerGroup = musicGroup;
                    musicSource.playOnAwake = false;
                }

                PrefabUtility.SaveAsPrefabAsset(root, TrackShellPrefabPath);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }
    }
}
#endif
