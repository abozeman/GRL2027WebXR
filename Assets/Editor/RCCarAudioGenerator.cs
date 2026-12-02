#if UNITY_EDITOR
using System;
using System.IO;
using System.Text;
using Fusion;
using GRL.Audio;
using UnityEditor;
using UnityEngine;
using UnityEngine.Audio;

namespace GRL.EditorTools
{
    /// <summary>
    /// Synthesizes two seamless, click-free 4.0-second 44100 Hz 16-bit mono PCM WAV loops
    /// modeled on a 1/18-scale Traxxas LaTrax Desert Prerunner on EVA foam floor tiles,
    /// configures Quest + WebGL zero-latency import settings, and wires RCCarSpatialAudio
    /// onto LiveCar, GhostCar, and SimCar prefabs without altering Photon Fusion bake state.
    /// </summary>
    public static class RCCarAudioGenerator
    {
        public const int SampleRate = 44100;
        public const float DurationSeconds = 4.0f;
        public const int SampleCount = 176400; // 44100 * 4.0s exact

        public const string DrivetrainWavPath = "Assets/Audio/RC_DrivetrainLoop.wav";
        public const string TireScrubWavPath = "Assets/Audio/RC_FoamTireScrubLoop.wav";
        public const string AudioMixerPath = "Assets/Audio/GRLTrackAudioMixer.mixer";
        public const string MachineSfxGroupName = "MachineSFX";

        private static readonly string[] CarPrefabPaths =
        {
            "Assets/Prefabs/Cars/LiveCar.prefab",
            "Assets/Prefabs/Cars/GhostCar.prefab",
            "Assets/Prefabs/Cars/SimCar.prefab"
        };

        [MenuItem("GRL/Audio/Generate RC Car Audio Stems & Wire Prefabs")]
        public static void GenerateAudioAndWirePrefabsMenu()
        {
            GenerateAudioAndWirePrefabs();
        }

        [MenuItem("GRL/Audio/Generate RC Car Audio Stems Only")]
        public static void GenerateAudioStemsOnlyMenu()
        {
            GenerateAudioStems();
        }

        [MenuItem("GRL/Audio/Wire RCCarSpatialAudio on Car Prefabs")]
        public static void WireCarPrefabsMenu()
        {
            WireAllCarPrefabs();
        }

        public static void GenerateAudioAndWirePrefabsBatch()
        {
            try
            {
                GenerateAudioAndWirePrefabs();
                Debug.Log("[RCCarAudioGenerator] BATCH COMPLETE: Generated WAV stems, configured AudioClips, and wired all car prefabs.");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[RCCarAudioGenerator] BATCH FAILED: {ex}");
                if (Application.isBatchMode)
                {
                    EditorApplication.Exit(1);
                }
            }
        }

        public static void GenerateAudioAndWirePrefabs()
        {
            GenerateAudioStems();
            WireAllCarPrefabs();
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
        }

        public static void GenerateAudioStems()
        {
            string audioDir = Path.GetDirectoryName(Path.GetFullPath(DrivetrainWavPath));
            if (!string.IsNullOrEmpty(audioDir) && !Directory.Exists(audioDir))
            {
                Directory.CreateDirectory(audioDir);
            }

            double[] drivetrainSamples = SynthesizeDrivetrainLoop(SampleCount, SampleRate);
            VerifySeamlessLoop("RC_DrivetrainLoop", drivetrainSamples, expectedPeakDb: -2.0);
            WriteMono16BitWav(DrivetrainWavPath, drivetrainSamples, SampleRate);

            double[] tireScrubSamples = SynthesizeFoamTireScrubLoop(SampleCount, SampleRate);
            VerifySeamlessLoop("RC_FoamTireScrubLoop", tireScrubSamples, expectedPeakDb: -3.0);
            WriteMono16BitWav(TireScrubWavPath, tireScrubSamples, SampleRate);

            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

            ConfigureAudioClipImporter(DrivetrainWavPath);
            ConfigureAudioClipImporter(TireScrubWavPath);

            VerifyImportedClip(DrivetrainWavPath);
            VerifyImportedClip(TireScrubWavPath);
        }

        /// <summary>
        /// Modeled on a 1/18 Traxxas LaTrax Desert Prerunner at steady reference cruise (~0.85 m/s).
        /// Every frequency has an exact integer cycle count over 4.000s (176400 samples) for zero wrap discontinuity:
        ///   - Spur/pinion gear-mesh saw/triangle blend: 390.0 Hz (1560 cyc, 0.42), 780.0 Hz (3120 cyc, 0.28),
        ///     1170.0 Hz (4680 cyc, 0.14), lightly waveshaped for plastic/metal gear-tooth rasp.
        ///   - Brushed DC motor commutator / ESC whine: 2145.0 Hz (8580 cyc, 0.09) + 2925.0 Hz (11700 cyc, 0.04).
        ///   - Drivetrain torque ripple: 13.0 Hz (52 cyc, 5% AM).
        ///   - Peak normalized to -2.0 dBFS.
        /// </summary>
        private static double[] SynthesizeDrivetrainLoop(int sampleCount, int sampleRate)
        {
            double[] buffer = new double[sampleCount];
            const double twoPi = 2.0 * Math.PI;

            const double f1 = 390.0;   // 1560 exact cycles in 4.0s
            const double f2 = 780.0;   // 3120 exact cycles in 4.0s
            const double f3 = 1170.0;  // 4680 exact cycles in 4.0s
            const double fEsc1 = 2145.0; // 8580 exact cycles in 4.0s
            const double fEsc2 = 2925.0; // 11700 exact cycles in 4.0s
            const double fRipple = 13.0; // 52 exact cycles in 4.0s

            double tanhNorm = Math.Tanh(1.45);

            for (int i = 0; i < sampleCount; i++)
            {
                double t = (double)i / sampleRate;

                // Fundamental + 2nd + 3rd spur/pinion gear-mesh saw/triangle blend (band-limited, exact periodic)
                double gear1 = 0.42 * SawTriangleBlend(f1 * t, sawMix: 0.42, maxHarmonics: 10);
                double gear2 = 0.28 * SawTriangleBlend(f2 * t, sawMix: 0.35, maxHarmonics: 7);
                double gear3 = 0.14 * SawTriangleBlend(f3 * t, sawMix: 0.25, maxHarmonics: 5);

                double gearMeshRaw = gear1 + gear2 + gear3;

                // Light asymmetric soft waveshaping for plastic spur + steel pinion gear-tooth rasp
                double gearMeshShaped = (Math.Tanh((gearMeshRaw + 0.06 * gearMeshRaw * gearMeshRaw) * 1.45) / tanhNorm);

                // Brushed DC motor commutator / ESC whine (exact integer cycles)
                double escWhine =
                    0.09 * Math.Sin(twoPi * fEsc1 * t) +
                    0.04 * Math.Sin(twoPi * fEsc2 * t);

                // Subtle 13.0 Hz drivetrain torque ripple (5% amplitude modulation)
                double torqueRipple = 1.0 + 0.05 * Math.Sin(twoPi * fRipple * t);

                buffer[i] = (gearMeshShaped + escWhine) * torqueRipple;
            }

            RemoveDcOffset(buffer);
            PeakNormalizeDb(buffer, targetPeakDb: -2.0);
            return buffer;
        }

        /// <summary>
        /// Modeled on knobby 1/18 rubber tires rolling and scrubbing across interlocking EVA foam floor tiles:
        ///   - Seamless circular-filtered pink-noise band at 180 Hz - 420 Hz (foam surface rub).
        ///   - Softer 900 Hz - 1600 Hz lateral rubber scrub sheen.
        ///   - Subtle periodic 19.0 Hz amplitude flutter (76 exact cycles) simulating interlocking foam tile seams.
        ///   - Peak normalized to -3.0 dBFS.
        /// Uses 2-pass circular IIR filtering so filter states match to machine precision across sample N-1 -> 0.
        /// </summary>
        private static double[] SynthesizeFoamTireScrubLoop(int sampleCount, int sampleRate)
        {
            var rng = new System.Random(20270118);
            double[] white = new double[sampleCount];
            for (int i = 0; i < sampleCount; i++)
            {
                white[i] = rng.NextDouble() * 2.0 - 1.0;
            }

            // Circular Paul Kellet pink-noise filter (2 full passes -> zero loop-boundary state discontinuity)
            double[] pink = CircularPinkFilter(white);

            // Band 1: 180 Hz - 420 Hz foam surface rub (geometric center ~275 Hz, Q = 1.15, cascaded 2 stages)
            double[] foamRub = CircularBandPass(pink, sampleRate, centerHz: 275.0, q: 1.15);
            foamRub = CircularBandPass(foamRub, sampleRate, centerHz: 275.0, q: 1.15);

            // Band 2: 900 Hz - 1600 Hz softer lateral rubber scrub sheen (geometric center 1200 Hz, Q = 1.71, cascaded 2 stages)
            double[] rubberSheen = CircularBandPass(pink, sampleRate, centerHz: 1200.0, q: 1.71);
            rubberSheen = CircularBandPass(rubberSheen, sampleRate, centerHz: 1200.0, q: 1.71);

            // Normalize each band by RMS so the foam rub dominates warmly while rubber sheen adds crisp lateral texture
            NormalizeRms(foamRub, targetRms: 0.24);
            NormalizeRms(rubberSheen, targetRms: 0.085);

            double[] output = new double[sampleCount];
            const double twoPi = 2.0 * Math.PI;
            const double fSeam = 19.0; // 76 exact integer cycles in 4.0s

            for (int i = 0; i < sampleCount; i++)
            {
                double t = (double)i / sampleRate;
                // Subtle periodic 19.0 Hz interlocking foam tile seam flutter
                double seamFlutter = 1.0 + 0.13 * Math.Sin(twoPi * fSeam * t) + 0.03 * Math.Sin(twoPi * (fSeam * 2.0) * t);
                output[i] = (foamRub[i] + rubberSheen[i]) * seamFlutter;
            }

            RemoveDcOffset(output);
            PeakNormalizeDb(output, targetPeakDb: -3.0);
            return output;
        }

        private static double SawTriangleBlend(double cycles, double sawMix, int maxHarmonics)
        {
            double frac = cycles - Math.Floor(cycles);

            // Phase-aligned triangle wave (starts at 0 at frac = 0)
            double shifted = frac + 0.25;
            if (shifted >= 1.0) shifted -= 1.0;
            double tri = 1.0 - 4.0 * Math.Abs(shifted - 0.5);

            // Band-limited periodic sawtooth via Fourier series (exact period = 1.0, alias-free)
            double saw = 0.0;
            double twoPiFrac = 2.0 * Math.PI * frac;
            for (int k = 1; k <= maxHarmonics; k++)
            {
                // Gentle Gibbs attenuation at highest harmonics for warm plastic gear rasp
                double gibbs = Math.Cos((k - 1) * Math.PI / (2.0 * maxHarmonics));
                saw += (gibbs / k) * Math.Sin(k * twoPiFrac);
            }
            saw *= (2.0 / Math.PI);

            return (1.0 - sawMix) * tri + sawMix * saw;
        }

        private static double[] CircularPinkFilter(double[] white)
        {
            int n = white.Length;
            double[] pink = new double[n];
            double b0 = 0, b1 = 0, b2 = 0, b3 = 0, b4 = 0, b5 = 0, b6 = 0;

            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < n; i++)
                {
                    double w = white[i];
                    b0 = 0.99886 * b0 + w * 0.0555179;
                    b1 = 0.99332 * b1 + w * 0.0750759;
                    b2 = 0.96900 * b2 + w * 0.1538520;
                    b3 = 0.86650 * b3 + w * 0.3104856;
                    b4 = 0.55000 * b4 + w * 0.5329522;
                    b5 = -0.7616 * b5 - w * 0.0168980;
                    double p = b0 + b1 + b2 + b3 + b4 + b5 + b6 + w * 0.5362;
                    b6 = w * 0.115926;

                    if (pass == 1)
                    {
                        pink[i] = p * 0.11;
                    }
                }
            }

            return pink;
        }

        private static double[] CircularBandPass(double[] input, int sampleRate, double centerHz, double q)
        {
            // Audio EQ Cookbook (RBJ) constant-0-dB-peak-gain bandpass biquad
            double w0 = 2.0 * Math.PI * centerHz / sampleRate;
            double sinW0 = Math.Sin(w0);
            double cosW0 = Math.Cos(w0);
            double alpha = sinW0 / (2.0 * q);

            double b0 = alpha;
            double b1 = 0.0;
            double b2 = -alpha;
            double a0 = 1.0 + alpha;
            double a1 = -2.0 * cosW0;
            double a2 = 1.0 - alpha;

            b0 /= a0;
            b1 /= a0;
            b2 /= a0;
            a1 /= a0;
            a2 /= a0;

            int n = input.Length;
            double[] output = new double[n];
            double z1 = 0.0;
            double z2 = 0.0;

            // Two full passes around circular buffer eliminate all IIR startup transient
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < n; i++)
                {
                    double x = input[i];
                    double y = b0 * x + z1;
                    z1 = b1 * x - a1 * y + z2;
                    z2 = b2 * x - a2 * y;

                    if (pass == 1)
                    {
                        output[i] = y;
                    }
                }
            }

            return output;
        }

        private static void RemoveDcOffset(double[] samples)
        {
            double sum = 0.0;
            for (int i = 0; i < samples.Length; i++) sum += samples[i];
            double mean = sum / samples.Length;
            for (int i = 0; i < samples.Length; i++) samples[i] -= mean;
        }

        private static void NormalizeRms(double[] samples, double targetRms)
        {
            double sumSq = 0.0;
            for (int i = 0; i < samples.Length; i++) sumSq += samples[i] * samples[i];
            double rms = Math.Sqrt(sumSq / samples.Length);
            if (rms <= 1e-12) return;
            double gain = targetRms / rms;
            for (int i = 0; i < samples.Length; i++) samples[i] *= gain;
        }

        private static void PeakNormalizeDb(double[] samples, double targetPeakDb)
        {
            double peak = 0.0;
            for (int i = 0; i < samples.Length; i++)
            {
                double a = Math.Abs(samples[i]);
                if (a > peak) peak = a;
            }
            if (peak <= 1e-12) return;

            double targetLinear = Math.Pow(10.0, targetPeakDb / 20.0);
            double scale = targetLinear / peak;
            for (int i = 0; i < samples.Length; i++)
            {
                samples[i] *= scale;
            }
        }

        private static void VerifySeamlessLoop(string label, double[] samples, double expectedPeakDb)
        {
            int n = samples.Length;
            double peak = 0.0;
            double sumSq = 0.0;
            double maxNeighborDiff = 0.0;

            for (int i = 0; i < n; i++)
            {
                double v = samples[i];
                double a = Math.Abs(v);
                if (a > peak) peak = a;
                sumSq += v * v;

                if (i > 0)
                {
                    double d = Math.Abs(v - samples[i - 1]);
                    if (d > maxNeighborDiff) maxNeighborDiff = d;
                }
            }

            double wrapDelta = Math.Abs(samples[0] - samples[n - 1]);
            double peakDb = 20.0 * Math.Log10(Math.Max(1e-12, peak));
            double rmsDb = 20.0 * Math.Log10(Math.Max(1e-12, Math.Sqrt(sumSq / n)));

            // Wrap delta must be within normal single-sample slew rate (zero discontinuity)
            if (wrapDelta > maxNeighborDiff * 1.15 + 0.005)
            {
                throw new InvalidOperationException(
                    $"[{label}] Seamless loop check failed: wrapDelta={wrapDelta:F6} exceeds maxNeighborDiff={maxNeighborDiff:F6}.");
            }

            Debug.Log(
                $"[RCCarAudioGenerator] Verified '{label}': samples={n} ({n / (double)SampleRate:F3}s @ {SampleRate}Hz), " +
                $"peak={peakDb:F2} dBFS (target {expectedPeakDb:F1} dBFS), rms={rmsDb:F2} dBFS, " +
                $"wrapDelta={wrapDelta:F6} (maxStep={maxNeighborDiff:F6}) -> SEAMLESS.");
        }

        private static void WriteMono16BitWav(string assetPath, double[] samples, int sampleRate)
        {
            string fullPath = Path.GetFullPath(assetPath);
            int numSamples = samples.Length;
            const short numChannels = 1;
            const short bitsPerSample = 16;
            int byteRate = sampleRate * numChannels * (bitsPerSample / 8);
            short blockAlign = (short)(numChannels * (bitsPerSample / 8));
            int dataSize = numSamples * blockAlign;
            int riffChunkSize = 36 + dataSize;

            using (var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var bw = new BinaryWriter(fs, Encoding.ASCII))
            {
                // RIFF header
                bw.Write(Encoding.ASCII.GetBytes("RIFF"));
                bw.Write(riffChunkSize);
                bw.Write(Encoding.ASCII.GetBytes("WAVE"));

                // fmt subchunk
                bw.Write(Encoding.ASCII.GetBytes("fmt "));
                bw.Write(16); // PCM subchunk size
                bw.Write((short)1); // AudioFormat = 1 (PCM)
                bw.Write(numChannels);
                bw.Write(sampleRate);
                bw.Write(byteRate);
                bw.Write(blockAlign);
                bw.Write(bitsPerSample);

                // data subchunk
                bw.Write(Encoding.ASCII.GetBytes("data"));
                bw.Write(dataSize);

                for (int i = 0; i < numSamples; i++)
                {
                    double clamped = Math.Max(-1.0, Math.Min(1.0, samples[i]));
                    short pcm = (short)Math.Round(clamped * 32767.0);
                    bw.Write(pcm);
                }
            }

            long fileBytes = new FileInfo(fullPath).Length;
            Debug.Log($"[RCCarAudioGenerator] Wrote '{assetPath}' ({fileBytes:N0} bytes).");
        }

        private static void ConfigureAudioClipImporter(string assetPath)
        {
            AudioImporter importer = AssetImporter.GetAtPath(assetPath) as AudioImporter;
            if (importer == null)
            {
                throw new InvalidOperationException($"Could not load AudioImporter for '{assetPath}'.");
            }

            importer.forceToMono = true;
            importer.loadInBackground = false;
            importer.ambisonic = false;

            AudioImporterSampleSettings settings = importer.defaultSampleSettings;
            settings.loadType = AudioClipLoadType.DecompressOnLoad;
            settings.compressionFormat = AudioCompressionFormat.PCM;
            settings.sampleRateSetting = AudioSampleRateSetting.PreserveSampleRate;
            settings.preloadAudioData = true;
            importer.defaultSampleSettings = settings;

            // Preserve exact -2.0 dBFS / -3.0 dBFS peak levels rather than auto-normalizing to 0 dBFS on mono import
            SerializedObject importerSo = new SerializedObject(importer);
            SerializedProperty normalizeProp = importerSo.FindProperty("m_Normalize");
            if (normalizeProp != null)
            {
                normalizeProp.boolValue = false;
                importerSo.ApplyModifiedPropertiesWithoutUndo();
            }

            importer.SaveAndReimport();
            Debug.Log($"[RCCarAudioGenerator] Configured AudioImporter '{assetPath}': ForceToMono=true, LoadInBackground=false, LoadType=DecompressOnLoad, Format=PCM.");
        }

        private static void VerifyImportedClip(string assetPath)
        {
            AudioClip clip = AssetDatabase.LoadAssetAtPath<AudioClip>(assetPath);
            if (clip == null)
            {
                throw new InvalidOperationException($"Failed to load AudioClip at '{assetPath}'.");
            }

            if (clip.channels != 1 || clip.frequency != SampleRate || Mathf.Abs(clip.length - DurationSeconds) > 0.01f)
            {
                throw new InvalidOperationException(
                    $"AudioClip '{assetPath}' spec mismatch: ch={clip.channels}, freq={clip.frequency}, len={clip.length:F3}s.");
            }

            Debug.Log($"[RCCarAudioGenerator] Verified AudioClip '{assetPath}': {clip.channels}ch, {clip.frequency}Hz, {clip.length:F3}s, loadType={clip.loadType}, loadInBackground={clip.loadInBackground}.");
        }

        public static void WireAllCarPrefabs()
        {
            AudioClip driveClip = AssetDatabase.LoadAssetAtPath<AudioClip>(DrivetrainWavPath);
            AudioClip scrubClip = AssetDatabase.LoadAssetAtPath<AudioClip>(TireScrubWavPath);
            if (driveClip == null || scrubClip == null)
            {
                throw new InvalidOperationException("RC car AudioClips missing. Run GenerateAudioStems() first.");
            }

            AudioMixer mixer = AssetDatabase.LoadAssetAtPath<AudioMixer>(AudioMixerPath);
            AudioMixerGroup machineSfxGroup = null;
            if (mixer != null)
            {
                AudioMixerGroup[] groups = mixer.FindMatchingGroups(MachineSfxGroupName);
                if (groups != null && groups.Length > 0)
                {
                    machineSfxGroup = groups[0];
                }
            }

            if (machineSfxGroup == null)
            {
                Debug.LogWarning($"[RCCarAudioGenerator] Could not find '{MachineSfxGroupName}' AudioMixerGroup on '{AudioMixerPath}'.");
            }

            for (int i = 0; i < CarPrefabPaths.Length; i++)
            {
                WireCarPrefab(CarPrefabPaths[i], driveClip, scrubClip, mixer, machineSfxGroup);
            }
        }

        private static void WireCarPrefab(
            string prefabPath,
            AudioClip driveClip,
            AudioClip scrubClip,
            AudioMixer mixer,
            AudioMixerGroup machineSfxGroup)
        {
            GameObject root = PrefabUtility.LoadPrefabContents(prefabPath);
            if (root == null)
            {
                throw new InvalidOperationException($"Could not load car prefab '{prefabPath}'.");
            }

            try
            {
                // Capture Fusion NetworkObject state BEFORE edits so we guarantee zero drift
                NetworkObject netObj = root.GetComponent<NetworkObject>();
                uint beforeSortKey = netObj != null ? netObj.SortKey : 0u;
                string beforeNbs = FormatNetworkBehaviours(netObj);
                int beforeNbCount = netObj != null && netObj.NetworkedBehaviours != null ? netObj.NetworkedBehaviours.Length : 0;

                // Append pure MonoBehaviour RCCarSpatialAudio on root (never alters NetworkBehaviour order)
                RCCarSpatialAudio spatialAudio = root.GetComponent<RCCarSpatialAudio>();
                if (spatialAudio == null)
                {
                    spatialAudio = root.AddComponent<RCCarSpatialAudio>();
                }

                // Create/reuse dedicated child 3D AudioSources so root's 2D CarLapCrossFeedback AudioSource is untouched
                AudioSource driveSrc = EnsureChildSpatialAudioSource(root.transform, RCCarSpatialAudio.DrivetrainChildName, driveClip, machineSfxGroup);
                AudioSource scrubSrc = EnsureChildSpatialAudioSource(root.transform, RCCarSpatialAudio.TireScrubChildName, scrubClip, machineSfxGroup);

                SerializedObject so = new SerializedObject(spatialAudio);
                so.FindProperty("drivetrainClip").objectReferenceValue = driveClip;
                so.FindProperty("tireScrubClip").objectReferenceValue = scrubClip;
                so.FindProperty("drivetrainSource").objectReferenceValue = driveSrc;
                so.FindProperty("tireScrubSource").objectReferenceValue = scrubSrc;
                so.FindProperty("targetMixer").objectReferenceValue = mixer;
                so.FindProperty("outputMixerGroup").objectReferenceValue = machineSfxGroup;
                so.FindProperty("mixerGroupName").stringValue = MachineSfxGroupName;
                so.FindProperty("minDistance").floatValue = 0.35f;
                so.FindProperty("maxDistance").floatValue = 6.5f;
                so.FindProperty("referenceTopSpeed").floatValue = 1.45f;
                so.FindProperty("parkedSpeedThreshold").floatValue = 0.03f;
                so.FindProperty("teleportSpeedClamp").floatValue = 4.0f;
                so.FindProperty("effectiveSoundSpeed").floatValue = 18.0f;
                so.FindProperty("dopplerIntensity").floatValue = 1.0f;
                so.ApplyModifiedPropertiesWithoutUndo();

                // Verify Fusion NetworkObject bake state remained 100% unchanged
                if (netObj != null)
                {
                    string afterNbs = FormatNetworkBehaviours(netObj);
                    int afterNbCount = netObj.NetworkedBehaviours != null ? netObj.NetworkedBehaviours.Length : 0;
                    if (netObj.SortKey != beforeSortKey || afterNbCount != beforeNbCount || afterNbs != beforeNbs)
                    {
                        throw new InvalidOperationException(
                            $"Fusion NetworkObject state drifted on '{prefabPath}': before(SortKey={beforeSortKey}, NBs={beforeNbs}) vs after(SortKey={netObj.SortKey}, NBs={afterNbs}).");
                    }
                }

                PrefabUtility.SaveAsPrefabAsset(root, prefabPath);
                Debug.Log(
                    $"[RCCarAudioGenerator] Wired '{prefabPath}' | RCCarSpatialAudio=OK | " +
                    $"Drivetrain='{driveClip.name}' | TireScrub='{scrubClip.name}' | " +
                    $"MixerGroup='{(machineSfxGroup != null ? machineSfxGroup.name : "None")}' | " +
                    $"Fusion SortKey={beforeSortKey} NBs({beforeNbCount})={beforeNbs} (UNCHANGED).");
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        private static AudioSource EnsureChildSpatialAudioSource(
            Transform parent,
            string childName,
            AudioClip clip,
            AudioMixerGroup mixerGroup)
        {
            Transform child = parent.Find(childName);
            GameObject childGo;
            if (child != null)
            {
                childGo = child.gameObject;
            }
            else
            {
                childGo = new GameObject(childName);
                childGo.transform.SetParent(parent, false);
                childGo.transform.localPosition = Vector3.zero;
                childGo.transform.localRotation = Quaternion.identity;
                childGo.transform.localScale = Vector3.one;
            }

            AudioSource src = childGo.GetComponent<AudioSource>();
            if (src == null)
            {
                src = childGo.AddComponent<AudioSource>();
            }

            src.playOnAwake = false;
            src.loop = true;
            src.spatialBlend = 1.0f;
            src.dopplerLevel = 0.0f;
            src.minDistance = 0.35f;
            src.maxDistance = 6.5f;
            src.rolloffMode = AudioRolloffMode.Custom;
            src.SetCustomCurve(AudioSourceCurveType.CustomRolloff, RCCarSpatialAudio.CreateArenaRolloffCurve(0.35f, 6.5f));
            src.volume = 0f;
            src.clip = clip;
            src.outputAudioMixerGroup = mixerGroup;

            return src;
        }

        private static string FormatNetworkBehaviours(NetworkObject no)
        {
            if (no == null || no.NetworkedBehaviours == null) return "[]";
            string[] names = new string[no.NetworkedBehaviours.Length];
            for (int i = 0; i < no.NetworkedBehaviours.Length; i++)
            {
                names[i] = no.NetworkedBehaviours[i] != null ? no.NetworkedBehaviours[i].GetType().Name : "NULL";
            }
            return "[" + string.Join(", ", names) + "]";
        }
    }
}
#endif
