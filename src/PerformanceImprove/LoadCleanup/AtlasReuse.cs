using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Kingmaker.Visual;
using Kingmaker.Visual.CharacterSystem;
using UnityEngine;
using UnityModManagerNet;

namespace PerformanceImprove.LoadCleanup
{
    // Only retain metadata alongside a live atlas. Ownership of every Unity texture stays with the game.
    internal static class AtlasReuse
    {
        private const string Owner = "PerformanceImprove.LoadCleanup.AtlasReuse";
        private static Harmony harmony;
        private static Action<CharacterAtlas> calculateRects;
        private static AccessTools.FieldRef<CharacterTextureDescription, bool> isEmpty;
        private static ConditionalWeakTable<CharacterAtlas, Snapshot> snapshots = new ConditionalWeakTable<CharacterAtlas, Snapshot>();
        private static UnityModManager.ModEntry host;
        private static bool enabled;
        internal static bool Enabled
        {
            get => enabled;
            set
            {
                if (enabled == value) return;
                enabled = value;
                if (enabled && host != null) Initialize(host);
            }
        }
        internal static bool Patched { get; private set; }
        internal static Exception LastError { get; private set; }
        internal static long Reused, Deduplicated, Built, DxtRequests, Readbacks;
        private static long buildTicks, readbackTicks, dxtTicks;
        internal static long BuildMs => Milliseconds(buildTicks);
        internal static long ReadbackMs => Milliseconds(readbackTicks);
        internal static long DxtMs => Milliseconds(dxtTicks);
        private static long Milliseconds(long ticks) => (long)(ticks * (1000.0 / Stopwatch.Frequency));

        internal struct Sample
        {
            internal Texture2D Texture;
            internal uint Version;
            private TextureWrapMode u, v;
            private FilterMode filter;
            private int anisotropy;
            private float bias;

            internal static bool TryRead(Texture2D texture, out Sample sample)
            {
                sample = default;
                if (!texture || texture.streamingMipmaps) return false;
                sample = new Sample
                {
                    Texture = texture, Version = texture.updateCount, u = texture.wrapModeU, v = texture.wrapModeV,
                    filter = texture.filterMode, anisotropy = texture.anisoLevel, bias = texture.mipMapBias
                };
                return true;
            }

            internal bool Matches(Sample other) =>
                ReferenceEquals(Texture, other.Texture) && Version == other.Version && u == other.u && v == other.v &&
                filter == other.filter && anisotropy == other.anisotropy && bias == other.bias;
        }

        internal struct Layer
        {
            internal Sample Source, AlphaMask;
            internal Texture LayoutKey;
            internal Rect Uv;
            internal float Roughness, Emission, Metallic;
            internal bool DontBlend;

            internal bool Matches(Layer other) =>
                Source.Matches(other.Source) && AlphaMask.Matches(other.AlphaMask) && Uv.Equals(other.Uv) &&
                Roughness == other.Roughness && Emission == other.Emission && Metallic == other.Metallic &&
                DontBlend == other.DontBlend;
        }

        internal sealed class Snapshot
        {
            internal Material Target;
            internal CharacterTextureChannel Channel;
            internal int Size, Quality;
            internal Layer[] Layers;
            internal RenderTexture Pending;
            internal Texture2D Result;
            internal uint Version;
            internal bool Replay;

            internal bool ReadLayout(CharacterAtlas atlas)
            {
                for (int i = 0; i < Layers.Length; i++)
                    if (!atlas.Rects.TryGetValue(Layers[i].LayoutKey, out Layers[i].Uv)) return false;
                return true;
            }

            internal bool Matches(Snapshot other)
            {
                if (!ReferenceEquals(Target, other.Target) || Channel != other.Channel || Size != other.Size ||
                    Quality != other.Quality || Layers.Length != other.Layers.Length) return false;
                for (int i = 0; i < Layers.Length; i++)
                    if (!Layers[i].Matches(other.Layers[i])) return false;
                return true;
            }

            internal bool IsCurrent(AtlasTexture output) =>
                output != null && output.CompressionComplete && !output.Destroyed &&
                !ReferenceEquals(Result, null) && ReferenceEquals(Result, output.Texture);

            internal bool CanReplay(AtlasTexture output) =>
                IsCurrent(output) && Result && !Result.isReadable && Result.updateCount == Version;

            // A queued replay still needs exactly one callback if the user toggled reuse off.
            internal bool TryReplay(CharacterAtlas atlas, RenderTexture pending,
                Action<CharacterAtlas, Texture2D> success, Action<CharacterAtlas> failure)
            {
                if (!Replay || !ReferenceEquals(pending, null)) return false;
                Replay = false;
                bool valid = false;
                try { valid = atlas != null && CanReplay(atlas.AtlasTexture); }
                catch (Exception ex) { LastError = ex; }
                if (valid) success?.Invoke(atlas, Result);
                else failure?.Invoke(atlas);
                return true;
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            private void Record(Texture2D output)
            {
                if (!output) return;
                Version = output.updateCount;
                Result = output;
            }

            internal Action<CharacterAtlas, Texture2D> Track(Action<CharacterAtlas, Texture2D> success)
            {
                Pending = null;
                return (atlas, output) =>
                {
                    // Failed/obsolete requests never reach the game's success callback.
                    try { if (!ReferenceEquals(output, null)) Record(output); }
                    catch (Exception ex) { LastError = ex; }
                    success?.Invoke(atlas, output);
                };
            }
        }

        private static Snapshot Capture(CharacterAtlas atlas, EquipmentEntity.PaintedTextures paint, Material target,
            List<CharacterTextureDescription> textures, Dictionary<CharacterTextureDescription, Texture> primary)
        {
            if (textures == null || textures.Count == 0 || !target) return null;
            var channel = atlas.Channel;
            var layers = new Layer[textures.Count];
            for (int i = 0; i < layers.Length; i++)
            {
                var desc = textures[i];
                if (desc == null || desc.UseShadowMask || isEmpty(desc) || !ReferenceEquals(paint.Get(desc), null)) return null;
                Texture2D source = channel == CharacterTextureChannel.Diffuse ? desc.ActiveTexture :
                    channel == CharacterTextureChannel.Normal ? desc.NormalTexture :
                    channel == CharacterTextureChannel.Masks ? desc.MaskTexture : null;
                ref Layer layer = ref layers[i];
                if (!Sample.TryRead(source, out layer.Source)) return null;
                if (ReferenceEquals(source, desc.DiffuseTexture)) layer.AlphaMask = layer.Source;
                else if (!Sample.TryRead(desc.DiffuseTexture, out layer.AlphaMask)) return null;
                layer.LayoutKey = channel == CharacterTextureChannel.Diffuse ? desc.ActiveTexture : primary[desc];
                var material = desc.GetMaterial();
                layer.DontBlend = desc.DontBlendAlphaChannel;
                layer.Roughness = material ? material.GetFloat(ShaderProps._Roughness) : 1f;
                layer.Emission = material ? material.GetFloat(ShaderProps._Emission) : 1f;
                layer.Metallic = material ? material.GetFloat(ShaderProps._Metallic) : 1f;
            }
            return new Snapshot
            {
                Target = target, Channel = channel, Size = (int)atlas.Size.x,
                Quality = QualitySettings.masterTextureLimit, Layers = layers
            };
        }

        private struct BuildState
        {
            internal Snapshot Input;
            internal long Start;
        }

        private static bool TryReuse(CharacterAtlas atlas, Snapshot current, RenderTexture uncompressed, ref long budget)
        {
            if (!snapshots.TryGetValue(atlas, out var saved)) return false;
            bool pending = ReferenceEquals(saved.Pending, uncompressed) && saved.Pending &&
                saved.Pending.IsCreated() && saved.Pending.updateCount == saved.Version;
            if (!pending && (!ReferenceEquals(uncompressed, null) || !saved.CanReplay(atlas.AtlasTexture))) return false;

            // RefreshData can change the layout without changing the texture list.
            calculateRects(atlas);
            if (!current.ReadLayout(atlas) || !saved.Matches(current)) return false;
            if (current.Channel != CharacterTextureChannel.Masks)
                current.Target.SetFloat(ShaderProps._UseNormalMapAtlas, current.Channel == CharacterTextureChannel.Normal ? 1f : 0f);
            atlas.UpdateMaterial(current.Target, pending ? (Texture)saved.Pending : saved.Result);
            if (pending) Deduplicated++;
            else
            {
                budget = 0;
                saved.Replay = true;
                Reused++;
            }
            return true;
        }

        private static bool BeforeBuild(CharacterAtlas __instance, EquipmentEntity.PaintedTextures __0, Material __1, bool __2, bool __3,
            List<CharacterTextureDescription> ___m_SortedTextures, Dictionary<CharacterTextureDescription, Texture> ___m_PrimaryTextureMap,
            RenderTexture ___m_UncompressedTexture, ref long ___m_TexureBudget, out BuildState __state)
        {
            __state = default;
            if (!Enabled || !TextureBurst.RuntimeOn || !__2 || !__3)
            {
                snapshots.Remove(__instance);
                return true;
            }
            try
            {
                Snapshot current = Capture(__instance, __0, __1, ___m_SortedTextures, ___m_PrimaryTextureMap);
                if (current != null && TryReuse(__instance, current, ___m_UncompressedTexture, ref ___m_TexureBudget)) return false;
                __state.Input = current;
            }
            catch (Exception ex)
            {
                LastError = ex;
                Enabled = false;
                host?.Logger?.Log("Atlas reuse stopped: " + ex.Message);
            }
            snapshots.Remove(__instance);
            __state.Start = Stopwatch.GetTimestamp();
            return true;
        }

        private static void AfterBuild(CharacterAtlas __instance, RenderTexture ___m_UncompressedTexture, BuildState __state)
        {
            if (__state.Start == 0) return;
            Built++;
            buildTicks += Stopwatch.GetTimestamp() - __state.Start;
            if (__state.Input == null || ReferenceEquals(___m_UncompressedTexture, null)) return;
            try
            {
                if (!__state.Input.ReadLayout(__instance)) return;
                __state.Input.Pending = ___m_UncompressedTexture;
                __state.Input.Version = ___m_UncompressedTexture.updateCount;
                snapshots.Remove(__instance);
                snapshots.Add(__instance, __state.Input);
            }
            catch (Exception ex) { LastError = ex; }
        }

        private static bool BeforeCompress(CharacterAtlas __instance, ref Action<CharacterAtlas, Texture2D> __1,
            Action<CharacterAtlas> __2, RenderTexture ___m_UncompressedTexture)
        {
            if (!snapshots.TryGetValue(__instance, out var saved)) return true;
            if (saved.TryReplay(__instance, ___m_UncompressedTexture, __1, __2)) return false;
            if (ReferenceEquals(saved.Pending, null) || !ReferenceEquals(saved.Pending, ___m_UncompressedTexture)) return true;
            __1 = saved.Track(__1);
            return true;
        }

        private sealed class Timing { internal long Start, LastMip; }
        private static ConditionalWeakTable<object, Timing> timings = new ConditionalWeakTable<object, Timing>();

        internal static void StartRequest(object __instance)
        {
            if (!Enabled || !TextureBurst.RuntimeOn) return;
            timings.Remove(__instance);
            timings.Add(__instance, new Timing { Start = Stopwatch.GetTimestamp() });
            Interlocked.Increment(ref DxtRequests);
        }

        internal static void Readback(object __instance)
        {
            if (!timings.TryGetValue(__instance, out var timing)) return;
            timing.LastMip = Stopwatch.GetTimestamp();
            Interlocked.Increment(ref Readbacks);
        }

        // Wall time per request, including scheduling between the last mip and main-thread completion.
        internal static void FinishRequest(object __instance)
        {
            if (!timings.TryGetValue(__instance, out var timing)) return;
            timings.Remove(__instance);
            if (timing.LastMip == 0) return;
            Interlocked.Add(ref readbackTicks, timing.LastMip - timing.Start);
            Interlocked.Add(ref dxtTicks, Stopwatch.GetTimestamp() - timing.LastMip);
        }

        internal static void Initialize(UnityModManager.ModEntry entry)
        {
            host = entry;
            if (!Enabled || Patched) return;
            try
            {
                LastError = null;
                var type = typeof(CharacterAtlas);
                if (!WrathLifecycleFix.GameCompatibility.Matches(type.Assembly.Location))
                    throw new InvalidOperationException("Unsupported Assembly-CSharp version for character atlas reuse.");
                calculateRects = (Action<CharacterAtlas>)AccessTools.DeclaredMethod(type, "CalculateRects").CreateDelegate(typeof(Action<CharacterAtlas>));
                isEmpty = AccessTools.FieldRefAccess<CharacterTextureDescription, bool>("IsEmpty");
                harmony = new Harmony(Owner);
                HarmonyMethod Method(string name) => new HarmonyMethod(typeof(AtlasReuse), name);
                harmony.Patch(AccessTools.DeclaredMethod(type, "CompressAsync"), prefix: Method(nameof(BeforeCompress)));
                harmony.Patch(AccessTools.DeclaredMethod(type, "Build"), prefix: Method(nameof(BeforeBuild)), postfix: Method(nameof(AfterBuild)));
                Patched = true;
                var request = Type.GetType("Owlcat.Runtime.Visual.Dxt.DxtCompressorService+Request, DXTCompressor", true);
                harmony.Patch(AccessTools.DeclaredMethod(request, "RaiseDoneEvent"), prefix: Method(nameof(FinishRequest)));
                harmony.Patch(AccessTools.DeclaredMethod(request, "OnReadbackDone"), postfix: Method(nameof(Readback)));
                harmony.Patch(AccessTools.DeclaredMethod(request, "Run"), prefix: Method(nameof(StartRequest)));
            }
            catch (Exception ex)
            {
                LastError = ex;
                entry?.Logger?.Log("Atlas " + (Patched ? "timing" : "reuse") + " unavailable: " + ex.Message);
                if (!Patched)
                {
                    Unload();
                    host = entry;
                }
            }
        }

        internal static void Unload()
        {
            try { harmony?.UnpatchAll(Owner); } catch { }
            harmony = null;
            host = null;
            Patched = false;
            snapshots = new ConditionalWeakTable<CharacterAtlas, Snapshot>();
            timings = new ConditionalWeakTable<object, Timing>();
        }
    }
}
