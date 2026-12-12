using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using dnlib.DotNet;
using HarmonyLib;
using Kingmaker.Blueprints;
using Kingmaker.Visual.CharacterSystem;
using PerformanceImprove.LoadCleanup;
using UnityEngine;

internal static class AssetChecks
{
    private static T Empty<T>() => (T)FormatterServices.GetUninitializedObject(typeof(T));

    private static readonly Dictionary<PortraitData, Sprite> portraits = new Dictionary<PortraitData, Sprite>();
    private static int calls;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Sprite Decode(string path, Vector2Int size, TextureFormat format)
    {
        calls++;
        if (File.ReadAllText(path) == "invalid") throw new InvalidDataException();
        return Empty<Sprite>();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Register(PortraitData key, string path)
    {
        portraits[key] = Decode(path, new Vector2Int(256, 336), TextureFormat.BGRA32);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Copy(FileInfo source, string target) => source.CopyTo(target, false);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Get(PortraitData __instance, ref Sprite __result) =>
        !portraits.TryGetValue(__instance, out __result);

    private static void Portraits(Action<bool, string> check)
    {
        var source = new FileInfo(Path.GetTempFileName());
        string target = source.FullName + ".copy";
        var key = Empty<PortraitData>();
        bool previous = StartupModOptimizer.RuntimeOn;
        try
        {
            StartupModOptimizer.RuntimeOn = true;
            PortraitFastPath.Enabled = true;
            MethodInfo Method(string name) => AccessTools.DeclaredMethod(typeof(AssetChecks), name);
            check(PortraitFastPath.Install(Method(nameof(Copy)), Method(nameof(Register)), Method(nameof(Decode)), Method(nameof(Get))),
                "portrait copy and lazy decoding install together on matching IL");
            File.WriteAllText(source.FullName, "first");
            Copy(source, target);
            long skipped = PortraitFastPath.SkippedCopies;
            Copy(source, target);
            check(PortraitFastPath.SkippedCopies == skipped + 1 && File.ReadAllText(target) == "first",
                "matching portrait copy avoids a redundant destination-exists exception");
            File.WriteAllText(target, "player replacement");
            bool refused = false;
            try { Copy(source, target); }
            catch (IOException) { refused = true; }
            check(refused && File.ReadAllText(target) == "player replacement",
                "changed portrait preserves the mod's non-overwriting copy policy");
            calls = 0;
            Register(key, target);
            check(calls == 0, "portrait startup leaves decoding until first request");
            File.WriteAllText(target, "updated-original");
            Sprite image = null;
            check(!Get(key, ref image) && !ReferenceEquals(image, null) && calls == 1,
                "the first portrait request reads the latest file");
            Sprite first = image;
            check(!Get(key, ref image) && ReferenceEquals(first, image) && calls == 1,
                "unchanged portrait reuses its decoded sprite");
            File.WriteAllText(target, "invalid");
            check(!Get(key, ref image) && ReferenceEquals(first, image) && calls == 2,
                "a failed refresh retains the previous usable portrait");
            check(!Get(key, ref image) && ReferenceEquals(first, image) && calls == 2,
                "an unchanged corrupt portrait is not decoded on every UI lookup");
            File.WriteAllText(target, "refreshed");
            check(!Get(key, ref image) && !ReferenceEquals(first, image) && calls == 3,
                "a replaced file can be decoded again after a failed refresh");
            portraits[key] = first;
            check(!Get(key, ref image) && ReferenceEquals(first, image) && calls == 3,
                "a third-party replacement remains authoritative");
            portraits.Clear();
            Register(key, source.FullName);
            check(calls == 3, "a pending portrait can still be materialized when disabled");
            PortraitFastPath.Enabled = false;
            check(calls == 4 && portraits.ContainsKey(key), "disabling flushes pending portraits before unpatching");
            Register(key, source.FullName);
            check(calls == 5, "disabling the portrait optimization restores immediate decode");
        }
        finally
        {
            PortraitFastPath.Unload();
            PortraitFastPath.Enabled = false;
            StartupModOptimizer.RuntimeOn = previous;
            portraits.Clear();
            File.Delete(target);
            File.Delete(source.FullName);
        }
    }

    private static void Layout(Action<bool, string> check)
    {
        using var game = ModuleDefMD.Load(typeof(CharacterAtlas).Assembly.Location);
        var atlas = game.Find(typeof(CharacterAtlas).FullName, false);
        var build = atlas.FindMethod("Build");
        var compress = atlas.FindMethod("CompressAsync");
        check(build.MethodSig.Params.Select(p => p.TypeName).SequenceEqual(new[] { "PaintedTextures", "Material", "Boolean", "Boolean" }) &&
            compress.MethodSig.Params.Select(p => p.TypeName).SequenceEqual(new[] { "DxtCompressorService", "Action`2", "Action`1" }) &&
            atlas.FindField("m_TexureBudget").FieldType.TypeName == "Int64" && atlas.FindField("m_UncompressedTexture") != null &&
            atlas.FindField("m_SortedTextures") != null && atlas.FindField("m_PrimaryTextureMap") != null,
            "retail atlas build and compression still expose the expected Harmony arguments");
        var completion = atlas.FindMethod("HandleCompressionDone").Body.Instructions;
        int apply = completion.ToList().FindIndex(i => i.Operand is IMethod m && m.Name == "Apply");
        check(apply > 0 && completion.Skip(apply).Any(i => i.Operand is IField f && f.Name == "m_OnTextureCompressed") &&
            completion.Skip(apply).Any(i => i.Operand is IMethod m && m.Name == "ClearTempValues"),
            "retail atlas compression applies the texture before the success callback and then cleans up");
        using var dxt = ModuleDefMD.Load(Path.Combine(Path.GetDirectoryName(game.Location), "DXTCompressor.dll"));
        var request = dxt.Find("Owlcat.Runtime.Visual.Dxt.DxtCompressorService", false).NestedTypes.Single(t => t.Name == "Request");
        check(request.FindMethod("Run") != null && request.FindMethod("OnReadbackDone") != null && request.FindMethod("RaiseDoneEvent") != null,
            "retail DXT request still exposes start, mip and completion instrumentation points");
    }

    private static void Atlas(Action<bool, string> check)
    {
        var source = Empty<Texture2D>();
        var first = new AtlasReuse.Layer { Source = new AtlasReuse.Sample { Texture = source, Version = 10 }, Roughness = 1 };
        var changed = first;
        check(first.Matches(changed), "identical atlas layers match");
        changed.Source.Version++;
        check(!first.Matches(changed), "source pixels changed in place invalidate atlas reuse");
        changed = first;
        changed.Source.Texture = Empty<Texture2D>();
        check(!first.Matches(changed), "replaced equipment invalidates atlas reuse even at the same revision");
        changed = first;
        changed.Uv = new Rect(0, 0, 10, 20);
        check(!first.Matches(changed), "UV layout changes invalidate atlas reuse");
        changed = first;
        changed.Roughness = 0.75f;
        check(!first.Matches(changed), "changed material values invalidate atlas reuse");
        var saved = new AtlasReuse.Snapshot { Layers = new[] { first, changed }, Size = 2048, Channel = CharacterTextureChannel.Masks };
        var next = new AtlasReuse.Snapshot { Layers = new[] { changed, first }, Size = 2048, Channel = CharacterTextureChannel.Masks };
        check(!saved.Matches(next), "atlas layering order matters");
        next.Layers = saved.Layers;
        check(saved.Matches(next), "same layout and channel can reuse a completed atlas");
        next.Quality = 1;
        check(!saved.Matches(next), "a changed mip limit invalidates atlas reuse");
        next.Quality = 0;
        next.Size = 1024;
        check(!saved.Matches(next), "resizing invalidates atlas reuse");
        next.Size = saved.Size;
        next.Channel = CharacterTextureChannel.Normal;
        check(!saved.Matches(next), "normal and mask atlas channels stay separate");
        var output = new AtlasTexture { Texture = source };
        saved.Result = source;
        check(!saved.IsCurrent(output), "pending atlas work cannot be replayed");
        output.CompressionComplete = true;
        output.Destroyed = true;
        check(!saved.IsCurrent(output), "a destroyed atlas cannot be replayed");
        output.Destroyed = false;
        output.Texture = Empty<Texture2D>();
        check(!saved.IsCurrent(output), "a replacement output cannot inherit the prior atlas cache");
        output.Texture = source;
        check(saved.IsCurrent(output), "the last successful output is eligible while owned by its atlas");
        saved.Result = null;
        check(!saved.IsCurrent(output), "failed compression has no reusable result even when marked complete");
        saved.Pending = Empty<RenderTexture>();
        int callbacks = 0;
        var tracked = saved.Track((atlas, result) => callbacks++);
        check(ReferenceEquals(saved.Pending, null), "submitting an atlas ends pre-compression deduplication");
        tracked(null, null);
        check(callbacks == 1 && ReferenceEquals(saved.Result, null), "a missing output still delivers the original atlas callback");
        saved.Replay = true;
        int rejected = 0;
        check(saved.TryReplay(null, null, tracked, atlas => rejected++) && rejected == 1 && callbacks == 1,
            "a queued atlas invalidated after disabling reuse gets a single failure callback");
        check(!saved.TryReplay(null, null, tracked, atlas => rejected++) && rejected == 1,
            "a drained replay cannot consume another compression request");
        var request = new object();
        long reads = AtlasReuse.Readbacks, requests = AtlasReuse.DxtRequests;
        AtlasReuse.Enabled = true;
        AtlasReuse.StartRequest(request);
        AtlasReuse.Readback(request);
        AtlasReuse.Readback(request);
        AtlasReuse.FinishRequest(request);
        AtlasReuse.Readback(request);
        AtlasReuse.Enabled = false;
        AtlasReuse.StartRequest(request);
        check(AtlasReuse.DxtRequests == requests + 1 && AtlasReuse.Readbacks == reads + 2,
            "DXT profiling ignores late mip callbacks and disabled requests");
    }

    internal static void Run(Action<bool, string> check)
    {
        Layout(check);
        Portraits(check);
        Atlas(check);
    }
}
