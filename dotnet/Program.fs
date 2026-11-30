module CadBench.Program

// ─────────────────────────────────────────────────────────────────────
// Change-density benchmark on classic Aardvark.Rendering (.NET, Vulkan).
//
// Mirrors the web bench (../App.fs) one level lower: NO window, NO
// Aardium/browser presentation — render objects are built directly
// (no scene graph), compiled to an IRenderTask and explicitly Run()
// into an offscreen FBO every frame. GPU time comes from an ITimeQuery
// passed via RenderToken (its blocking GetResult doubles as the frame
// sync), so frameMs is true end-to-end frame cost, not a vsync-clamped
// rAF delta.
//
// --heap activates the 5.7-prerelease HEAP renderer
// (Heap.ofRenderObjects): the N per-part render
// objects collapse into one bucket per effect, drawn as a single
// indirect multidraw against a shared arena through the auto-rewritten
// shader — the .NET equivalent of the wombat/WebGPU heap path.
//
// Modes:
//   --model synthetic        grid of n boxes (default, --n)
//   --model geforce-parts    converted CSF assets (../assets/<model>/)
//
// Output CSV: nParts,k,frameMs,editMs,gpuMs  (superset of the web
// bench's columns; tools/aggregate.py shows gpuMs when present).
// ─────────────────────────────────────────────────────────────────────

open System
open System.IO
open System.Diagnostics
open System.Text.Json
open System.Runtime.InteropServices
open Aardvark.Base
open Aardvark.Rendering
open FSharp.Data.Adaptive
open Aardvark.SceneGraph
open FShade

// ─── Shaders (HeapSpike pattern: per-draw uniforms by name; the heap
//     rewrite redirects the auto-detected per-draw field names) ──

module Shaders =
    type Vertex =
        { [<Position>] pos : V4f
          [<Color>]    c   : V4f
          [<Normal>]   n   : V3f }

    let shade (v : Vertex) =
        vertex {
            let m   : M44f = uniform?HeapModelTrafo
            let col : V4f  = uniform?HeapColor
            let vp  : M44f = uniform?ViewProjTrafo
            return { v with pos = vp * (m * v.pos); c = col; n = m.TransformDir v.n }
        }

    let shadeFrag (v : Vertex) =
        fragment {
            let l  = Vec.normalize (V3f(1.0f, 2.0f, 3.0f))
            let nn = Vec.normalize v.n
            let d  = 0.25f + 0.75f * max 0.0f (Vec.dot nn l)
            return V4f(v.c.XYZ * d, 1.0f)
        }

// ─── Args ─────────────────────────────────────────────────────────────

type Args =
    { Model   : string option
      N       : int
      Frames  : int
      Warmup  : int
      Size    : int
      Heap    : bool
      Churn   : bool
      Takeout : bool              // de-instance K parts into unique world-baked geometry (mirrors UE)
      InPlace : bool              // full unique scene up front, then in-place same-count vertex edits
      Subdiv : bool               // benchmark 2: count-changing edit (poke triangle 0) instead of same-count
      Orbit : bool                // camera-orbit: animate camera over static scene, measure frame time
      Trafo : bool                // transform edit: move/rotate k parts (per-part trafo uniform)
      Add : bool                  // benchmark 5a: ADD k new unique parts (population grows)
      Del : bool                  // benchmark 5b: DELETE k existing parts (population shrinks)
      EditOrder : string option   // shared deterministic edit-order file (same parts as UE)
      Ks      : int list option   // explicit sweep values (--ks 1,3,10)
      Assets  : string
      Out     : string }

let private parseArgs (argv: string[]) =
    let mutable a =
        { Model = None; N = 5004; Frames = 60; Warmup = 20; Size = 1024
          Heap = false; Churn = false; Takeout = false; InPlace = false; Subdiv = false; Orbit = false; Trafo = false; Add = false; Del = false; EditOrder = None; Ks = None
          Assets = Path.Combine(__SOURCE_DIRECTORY__, "..", "assets")
          Out = "results/dotnet.csv" }
    let rec go i =
        if i < argv.Length then
            match argv.[i] with
            | "--heap"   -> a <- { a with Heap = true }
            | "--churn"  -> a <- { a with Churn = true }
            | "--takeout" -> a <- { a with Takeout = true }
            | "--inplace" -> a <- { a with InPlace = true }
            | "--subdiv"  -> a <- { a with InPlace = true; Subdiv = true }
            | "--orbit"   -> a <- { a with Orbit = true }
            | "--trafo"   -> a <- { a with Trafo = true }
            | "--add"     -> a <- { a with Add = true }
            | "--del"     -> a <- { a with Del = true }
            | "--editorder" when i + 1 < argv.Length -> a <- { a with EditOrder = Some argv.[i+1] }
            | "--ks" when i + 1 < argv.Length ->
                a <- { a with Ks = Some (argv.[i+1].Split(',') |> Array.map int |> Array.toList) }
            | "--model" when i + 1 < argv.Length  -> a <- { a with Model = Some argv.[i+1] }
            | "--n"      when i + 1 < argv.Length -> a <- { a with N = int argv.[i+1] }
            | "--frames" when i + 1 < argv.Length -> a <- { a with Frames = int argv.[i+1] }
            | "--warmup" when i + 1 < argv.Length -> a <- { a with Warmup = int argv.[i+1] }
            | "--size"   when i + 1 < argv.Length -> a <- { a with Size = int argv.[i+1] }
            | "--assets" when i + 1 < argv.Length -> a <- { a with Assets = argv.[i+1] }
            | "--out"    when i + 1 < argv.Length -> a <- { a with Out = argv.[i+1] }
            | _ -> ()
            go (i + 1)
    go 0
    a

// Deterministic PRNG (xorshift32) — same edit pattern as the web bench.
let mutable private rngState = 0x9E3779B9u
let private rnd (bound: int) =
    let mutable x = rngState
    x <- x ^^^ (x <<< 13)
    x <- x ^^^ (x >>> 17)
    x <- x ^^^ (x <<< 5)
    rngState <- x
    int (x % uint32 bound)

// ─── Assembly (same naive structure as the web bench) ─────────────────

/// One unique object's geometry buffers; instances share these and
/// nothing else (the converter already emits compact per-part slices).
type Geometry =
    { Attrs : IAttributeProvider
      Index : BufferView
      FVC   : int }

type Assembly =
    { Geoms      : Geometry[]
      GeomRaw    : (V3f[] * V3f[] * int[])[]   // raw geom-local pos/nrm/idx, for world-baking a vertex edit
      PartGeom   : int[]
      PartColor  : C4f[]
      Trafos     : cval<Trafo3d>[]
      BaseTrafos : Trafo3d[]
      Angles     : float[]
      Center     : V3d
      Radius     : float }

    member this.N = this.Trafos.Length

    member this.EditPart (i: int) =
        this.Angles.[i] <- this.Angles.[i] + 0.05
        this.Trafos.[i].Value <-
            Trafo3d.RotationZ this.Angles.[i] * this.BaseTrafos.[i]

let private mkGeometry (positions: V3f[]) (normals: V3f[]) (index: int[]) =
    let bv (arr: Array) (t: Type) = BufferView(AVal.constant (ArrayBuffer(arr) :> IBuffer), t)
    { Attrs =
        AttributeProvider.ofList [
            DefaultSemantic.Positions, bv positions typeof<V3f>
            DefaultSemantic.Normals,   bv normals   typeof<V3f>
        ]
      Index = bv index typeof<int>
      FVC = index.Length }

let private synthetic (n: int) =
    let side = ceil (sqrt (float n)) |> int
    let bases =
        Array.init n (fun i ->
            Trafo3d.Translation(float (i % side) * 1.2, float (i / side) * 1.2, 0.0))
    let g = (IndexedGeometryPrimitives.Box.solidBox Box3d.Unit C4b.White).ToIndexed()
    let rawPos = g.IndexedAttributes.[DefaultSemantic.Positions] |> unbox<V3f[]>
    let rawNrm = g.IndexedAttributes.[DefaultSemantic.Normals]   |> unbox<V3f[]>
    let rawIdx = g.IndexArray |> unbox<int[]>
    let geom = mkGeometry rawPos rawNrm rawIdx
    let c = sqrt (float n) * 0.6
    { Geoms = [| geom |]
      GeomRaw = [| (rawPos, rawNrm, rawIdx) |]
      PartGeom = Array.zeroCreate n
      PartColor = Array.create n (C4f(0.62, 0.68, 0.78, 1.0))
      Trafos = bases |> Array.map cval
      BaseTrafos = bases; Angles = Array.zeroCreate n
      Center = V3d(c, c, 0.0); Radius = sqrt (float n) * 0.6 }

// ─── Converted-CSF model loader (same assets as the web bench) ───────

type private GeomJson = { v0: int; vn: int; i0: int; ic: int }
type private NodeJson = { g: int; c: float[]; tm: float[] }
type private ManifestJson =
    { geoms: GeomJson[]; nodes: NodeJson[]; center: float[]; radius: float }

let private loadModel (dir: string) =
    let manifest =
        use doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "manifest.json")))
        let r = doc.RootElement
        let floats (e: JsonElement) = [| for x in e.EnumerateArray() -> x.GetDouble() |]
        { geoms =
            [| for g in r.GetProperty("geoms").EnumerateArray() ->
                 { v0 = g.GetProperty("v0").GetInt32(); vn = g.GetProperty("vn").GetInt32()
                   i0 = g.GetProperty("i0").GetInt32(); ic = g.GetProperty("ic").GetInt32() } |]
          nodes =
            [| for n in r.GetProperty("nodes").EnumerateArray() ->
                 { g = n.GetProperty("g").GetInt32()
                   c = floats (n.GetProperty("c")); tm = floats (n.GetProperty("tm")) } |]
          center = floats (r.GetProperty("center"))
          radius = r.GetProperty("radius").GetDouble() }
    let posBytes = File.ReadAllBytes(Path.Combine(dir, "positions.bin"))
    let nrmBytes = File.ReadAllBytes(Path.Combine(dir, "normals.bin"))
    let idxBytes = File.ReadAllBytes(Path.Combine(dir, "indices.bin"))

    let geomRaw =
        manifest.geoms |> Array.map (fun g ->
            let pos = Array.zeroCreate<V3f> g.vn
            let nrm = Array.zeroCreate<V3f> g.vn
            let idx = Array.zeroCreate<int> g.ic
            MemoryMarshal.Cast<byte, V3f>(ReadOnlySpan(posBytes, g.v0 * 12, g.vn * 12)).CopyTo(Span pos)
            MemoryMarshal.Cast<byte, V3f>(ReadOnlySpan(nrmBytes, g.v0 * 12, g.vn * 12)).CopyTo(Span nrm)
            Buffer.BlockCopy(idxBytes, g.i0 * 4, idx, 0, g.ic * 4)
            (pos, nrm, idx))
    let geometries = geomRaw |> Array.map (fun (p, nr, ix) -> mkGeometry p nr ix)

    let bases =
        manifest.nodes |> Array.map (fun nd ->
            let m = M44d(nd.tm)
            Trafo3d(m, m.Inverse))
    { Geoms = geometries
      GeomRaw = geomRaw
      PartGeom = manifest.nodes |> Array.map (fun nd -> nd.g)
      PartColor = manifest.nodes |> Array.map (fun nd -> C4f(nd.c.[0], nd.c.[1], nd.c.[2], 1.0))
      Trafos = bases |> Array.map cval
      BaseTrafos = bases; Angles = Array.zeroCreate bases.Length
      Center = V3d manifest.center; Radius = manifest.radius }

// ─── Sweep ────────────────────────────────────────────────────────────

/// Log-spaced sweep: 1, 3, 10, 32, … up to and including N.
let private mkSweep (n: int) =
    [ 0 .. 12 ]
    |> List.map (fun i -> Math.Pow(10.0, float i / 2.0) |> round |> int)
    |> List.filter (fun k -> k >= 1 && k < n)
    |> List.distinct
    |> fun steps -> steps @ [ n ]

[<EntryPoint>]
let main argv =
    Aardvark.Init()
    let args = parseArgs argv

    let assembly =
        match args.Model with
        | Some m -> loadModel (Path.Combine(args.Assets, m))
        | None -> synthetic args.N
    let n = assembly.N
    let modelName = args.Model |> Option.defaultValue "synthetic"
    Log.line "model=%s n=%d frames=%d warmup=%d size=%d heap=%b"
        modelName n args.Frames args.Warmup args.Size args.Heap

    use app = new Aardvark.Application.Slim.VulkanApplication(false)
    let runtime = app.Runtime :> IRuntime

    // camera matches the web bench's initial orbit position
    let center, dist = assembly.Center, assembly.Radius * 3.0
    let view = CameraView.lookAt (center + V3d(dist, 0.0, dist * 0.3)) center V3d.OOI |> CameraView.viewTrafo
    let proj = Frustum.perspective 60.0 (dist * 0.01) (dist * 100.0) 1.0 |> Frustum.projTrafo
    let vpC = cval ((view * proj).Forward |> M44f.op_Explicit)        // mutable view-proj for camera orbit
    let viewProjU = vpC :> IAdaptiveValue

    let effect =
        Effect.compose [
            Effect.ofFunction Shaders.shade
            Effect.ofFunction Shaders.shadeFrag
        ]

    // one RenderObject per part — naive input, no instancing hints;
    // instances of the same unique object share its geometry buffers
    let mkRO (g: Geometry) (trafo: IAdaptiveValue) (color: C4f) =
        let ro = RenderObject()
        ro.Surface   <- Surface.Effect effect
        ro.Mode      <- IndexedGeometryMode.TriangleList
        ro.VertexAttributes <- g.Attrs
        ro.Indices   <- Some g.Index
        ro.DrawCalls <- DrawCalls.Direct (AVal.constant [| DrawCallInfo(FaceVertexCount = g.FVC, InstanceCount = 1) |])
        ro.Uniforms  <-
            UniformProvider.ofList [
                Symbol.Create "HeapModelTrafo", trafo
                Symbol.Create "HeapColor", (AVal.constant (color.ToV4f()) :> IAdaptiveValue)
                Symbol.Create "ViewProjTrafo", viewProjU
            ]
        ro :> IRenderObject

    let ros =
        Array.init n (fun i ->
            mkRO assembly.Geoms.[assembly.PartGeom.[i]]
                 (assembly.Trafos.[i] |> AVal.map (fun (t: Trafo3d) -> M44f.op_Explicit t.Forward) :> IAdaptiveValue)
                 assembly.PartColor.[i])

    // ── take-out mode: world-bake a part's vertices into UNIQUE geometry and
    //    add it as a fresh RO (mirrors UE's "pre-transform + add again" vertex
    //    edit). Baked verts are unique values, so the heap's value-dedup can't
    //    collapse them — byte-identical work to UE, no cheat.
    let mkBakedRO (i: int) =
        let g = assembly.PartGeom.[i]
        let (pos, nrm, idx) = assembly.GeomRaw.[g]
        let m = assembly.BaseTrafos.[i].Forward
        let bpos = pos |> Array.map (fun p  -> V3f (m.TransformPos (V3d p)))
        let bnrm = nrm |> Array.map (fun nv -> (V3f (m.TransformDir (V3d nv))).Normalized)
        mkRO (mkGeometry bpos bnrm idx)
             (AVal.constant M44f.Identity :> IAdaptiveValue)   // baked to world → identity model trafo
             assembly.PartColor.[i]
    let takeoutSet = if args.Takeout then Some (cset ros) else None
    let editOrder =
        match args.EditOrder with
        | Some f when File.Exists f ->
            File.ReadAllLines f |> Array.map int |> Array.filter (fun i -> i >= 0 && i < n)
        | _ ->
            let arr = Array.init n id   // deterministic fallback shuffle (xorshift)
            for i in n - 1 .. -1 .. 1 do
                let j = rnd (i + 1)
                let t = arr.[i] in arr.[i] <- arr.[j]; arr.[j] <- t
            arr
    let mutable takeoutCursor = 0
    let takeOutUpTo (target: int) =
        match takeoutSet with
        | Some set ->
            while takeoutCursor < target && takeoutCursor < editOrder.Length do
                let i = editOrder.[takeoutCursor]
                takeoutCursor <- takeoutCursor + 1
                set.Remove ros.[i] |> ignore        // drop the shared-geom instance
                set.Add (mkBakedRO i) |> ignore     // add unique world-baked geometry
        | None -> ()

    // ── in-place mode (benchmark 1: SAME-COUNT vertex edit). Each part's positions are
    //    a mutable buffer (cval). An edit mutates ONLY it; the runtime re-uploads only
    //    that buffer (O(Δ)) because it tracks which changed — no foreknowledge, just
    //    the dependency graph. The heap rides its own fast path here.
    let inplaceSet = if args.InPlace then Some (cset ros) else None
    let partPos = System.Collections.Generic.Dictionary<int, cval<IBuffer>>()
    let partNrm = System.Collections.Generic.Dictionary<int, cval<IBuffer>>()
    let partIdx = System.Collections.Generic.Dictionary<int, cval<IBuffer>>()
    let partFvc = System.Collections.Generic.Dictionary<int, cval<int>>()
    let partGeom = System.Collections.Generic.Dictionary<int, ResizeArray<V3f> * ResizeArray<V3f> * ResizeArray<int>>()  // pre-baked, grows on subdiv (no re-bake, no RO churn)
    let mutable ipCursor = 0
    let mkFastRO (i: int) =
        let g = assembly.PartGeom.[i]
        let (pos, nrm, idx) = assembly.GeomRaw.[g]
        let m = assembly.BaseTrafos.[i].Forward
        let bpos = pos |> Array.map (fun p -> V3f (m.TransformPos (V3d p)))
        let bnrm = nrm |> Array.map (fun nv -> (V3f (m.TransformDir (V3d nv))).Normalized)
        let posC = cval (ArrayBuffer(bpos) :> IBuffer)
        let nrmC = cval (ArrayBuffer(bnrm) :> IBuffer)
        let idxC = cval (ArrayBuffer(idx) :> IBuffer)
        let fvcC = cval idx.Length
        partPos.[i] <- posC; partNrm.[i] <- nrmC; partIdx.[i] <- idxC; partFvc.[i] <- fvcC
        partGeom.[i] <- (ResizeArray bpos, ResizeArray bnrm, ResizeArray idx)
        // build RO directly with mutable buffers + adaptive draw count (FVC follows the index buffer)
        let ro = RenderObject()
        ro.Surface   <- Surface.Effect effect
        ro.Mode      <- IndexedGeometryMode.TriangleList
        ro.VertexAttributes <- AttributeProvider.ofList [ DefaultSemantic.Positions, BufferView(posC, typeof<V3f>); DefaultSemantic.Normals, BufferView(nrmC, typeof<V3f>) ]
        ro.Indices   <- Some (BufferView(idxC, typeof<int>))
        ro.DrawCalls <- DrawCalls.Direct (fvcC |> AVal.map (fun n -> [| DrawCallInfo(FaceVertexCount = n, InstanceCount = 1) |]))
        ro.Uniforms  <-
            UniformProvider.ofList [
                Symbol.Create "HeapModelTrafo", (AVal.constant M44f.Identity :> IAdaptiveValue)
                Symbol.Create "HeapColor", (AVal.constant (assembly.PartColor.[i].ToV4f()) :> IAdaptiveValue)
                Symbol.Create "ViewProjTrafo", viewProjU ]
        ro :> IRenderObject
    let partRO = System.Collections.Generic.Dictionary<int, IRenderObject>()
    let buildFullDynamic () =
        match inplaceSet with
        | Some set ->
            for i in 0 .. n - 1 do
                set.Remove ros.[i] |> ignore
                let ro = mkFastRO i
                set.Add ro |> ignore
                partRO.[i] <- ro
        | None -> ()
    // all k edits applied in one transact ⇒ heap re-uploads the changed buffers in ONE frame
    let inPlaceEdit (k: int) =
        match inplaceSet with
        | Some set ->
            for _ in 1 .. k do
                let i = editOrder.[ipCursor % editOrder.Length]
                ipCursor <- ipCursor + 1
                if args.Subdiv then
                    // poke face 0: append to cached arrays, push grown buffers into the cvals — NO RO churn
                    match partGeom.TryGetValue i with
                    | true, (pos, nrm, idx) ->
                        let a0, b0, c0 = idx.[0], idx.[1], idx.[2]
                        pos.Add ((pos.[a0] + pos.[b0] + pos.[c0]) / 3.0f)
                        nrm.Add (((nrm.[a0] + nrm.[b0] + nrm.[c0]) / 3.0f).Normalized)
                        let ci = pos.Count - 1
                        idx.[2] <- ci                                   // tri0 -> (a0,b0,ci)
                        idx.Add b0; idx.Add c0; idx.Add ci              // + (b0,c0,ci)
                        idx.Add c0; idx.Add a0; idx.Add ci              // + (c0,a0,ci)
                        partPos.[i].Value <- (ArrayBuffer(pos.ToArray()) :> IBuffer)
                        partNrm.[i].Value <- (ArrayBuffer(nrm.ToArray()) :> IBuffer)
                        partIdx.[i].Value <- (ArrayBuffer(idx.ToArray()) :> IBuffer)
                        partFvc.[i].Value <- idx.Count
                    | _ -> ()
                else
                    match partPos.TryGetValue i with
                    | true, posC ->
                        let g = assembly.PartGeom.[i]
                        let (pos, _, _) = assembly.GeomRaw.[g]
                        let m = assembly.BaseTrafos.[i].Forward
                        let bpos = pos |> Array.map (fun p -> let w = V3f (m.TransformPos (V3d p)) in V3f(w.X, w.Y, w.Z + 0.001f))
                        posC.Value <- (ArrayBuffer(bpos) :> IBuffer)
                    | _ -> ()
        | None -> ()

    // ── add/remove mode (benchmark 5): structural population change.
    //    ADD: insert k brand-new UNIQUE parts (world-baked geometry, perturbed so the
    //    bytes can't dedup — a genuinely new CAD part, not an instance). Population N→N+k.
    //    DEL: remove k existing parts by the shared edit order. Population N→N−k.
    //    Both are O(Δ) on the heap: one cset insert/remove + one arena alloc/free; the
    //    single indirect multidraw absorbs the new/old count with no rebuild.
    let addremSet = if args.Add || args.Del then Some (cset ros) else None
    let gridSideAR = ceil (sqrt (float n)) |> int
    let mkAddRO (j: int) =
        // clone a part's geom, world-bake at a fresh grid slot, nudge one vertex by an
        // index-dependent epsilon so every added part is byte-unique (no value-dedup help).
        let src = editOrder.[j % editOrder.Length]
        let g = assembly.PartGeom.[src]
        let (pos, nrm, idx) = assembly.GeomRaw.[g]
        let off = V3f(float32 (j % gridSideAR) * 1.3f, float32 (j / gridSideAR % gridSideAR) * 1.3f, 1.5f)
        let eps = 1e-4f * float32 (1 + j % 97)
        let bpos = pos |> Array.mapi (fun vi p -> let w = V3f (assembly.BaseTrafos.[src].Forward.TransformPos (V3d p)) + off in if vi = 0 then w + V3f(eps, 0.0f, 0.0f) else w)
        let bnrm = nrm |> Array.map (fun nv -> (V3f (assembly.BaseTrafos.[src].Forward.TransformDir (V3d nv))).Normalized)
        mkRO (mkGeometry bpos bnrm idx) (AVal.constant M44f.Identity :> IAdaptiveValue) assembly.PartColor.[src]
    let mutable addCursor = 0
    // Pre-built RO pool so addUpTo only does cset.Add — isolates the
    // adaptive / heap pipeline cost from per-RO construction (mesh bake,
    // attribute arrays, UniformProvider, AVal, DrawCalls allocations all
    // happen at startup instead of per-add).
    let mutable addPool : IRenderObject[] = Array.empty
    let prebuildAddPool (maxAdd : int) =
        addPool <- Array.init maxAdd mkAddRO
    let addUpTo (target: int) =
        match addremSet with
        | Some set ->
            if addPool.Length = 0 then prebuildAddPool (max 30000 target)
            while addCursor < target do (set.Add addPool.[addCursor] |> ignore; addCursor <- addCursor + 1)
        | None -> ()
    let mutable delCursor = 0
    let delUpTo (target: int) =
        match addremSet with
        | Some set ->
            while delCursor < target && delCursor < editOrder.Length do
                set.Remove ros.[editOrder.[delCursor]] |> ignore
                delCursor <- delCursor + 1
        | None -> ()

    // ── churn mode: per frame remove r + add r (population constant) —
    //    small shared geometry, so this measures the STRUCTURAL paths
    //    (RO prepare/dispose, draw-record add/remove, arena alloc/free)
    let churnSet = if args.Churn then Some (cset ros) else None
    let churnMirror = ResizeArray ros
    let gridSide = ceil (sqrt (float n)) |> int
    let mkFresh () =
        let p = Trafo3d.Translation(float (rnd gridSide) * 1.2, float (rnd gridSide) * 1.2, 0.0)
        mkRO assembly.Geoms.[rnd assembly.Geoms.Length]
             (AVal.constant (M44f.op_Explicit p.Forward) :> IAdaptiveValue)
             (C4f(0.62, 0.68, 0.78, 1.0))
    let doEdits (k: int) =
        match churnSet with
        | Some set ->
            for _ in 1 .. k do
                let i = rnd churnMirror.Count
                let dead = churnMirror.[i]
                churnMirror.[i] <- churnMirror.[churnMirror.Count - 1]
                churnMirror.RemoveAt(churnMirror.Count - 1)
                set.Remove dead |> ignore
                let fresh = mkFresh ()
                churnMirror.Add fresh
                set.Add fresh |> ignore
        | None ->
            for _ in 1 .. k do assembly.EditPart (rnd n)

    let objects =
        let set =
            match churnSet, takeoutSet, inplaceSet, addremSet with
            | Some s, _, _, _ -> s :> aset<IRenderObject>
            | _, Some s, _, _ -> s :> aset<IRenderObject>
            | _, _, Some s, _ -> s :> aset<IRenderObject>
            | _, _, _, Some s -> s :> aset<IRenderObject>
            | None, None, None, None -> ASet.ofArray ros
        if args.Heap then
            Heap.ofRenderObjects runtime set
        else set

    // offscreen FBO — no window, no swapchain, no Aardium blit
    let size = V2i args.Size
    use signature =
        runtime.CreateFramebufferSignature([
            DefaultSemantic.Colors,       TextureFormat.Rgba8
            DefaultSemantic.DepthStencil, TextureFormat.Depth24Stencil8
        ])
    let colorTex = runtime.CreateTexture2D(size, TextureFormat.Rgba8)
    let depthTex = runtime.CreateTexture2D(size, TextureFormat.Depth24Stencil8)
    let fbo =
        runtime.CreateFramebuffer(signature, Map.ofList [
            DefaultSemantic.Colors,       colorTex.GetOutputView()
            DefaultSemantic.DepthStencil, depthTex.GetOutputView()
        ])
    let output = OutputDescription.ofFramebuffer fbo

    use task =
        RenderTask.ofList [
            runtime.CompileClear(signature, clear { color (C4f(0.063, 0.07, 0.086)); depth 1.0 })
            runtime.CompileRender(signature, objects)
        ]

    let gpuQuery = runtime.CreateTimeQuery()
    let token = { RenderToken.Empty with Queries = [ gpuQuery ] }

    let renderFrame () =
        task.Run(AdaptiveToken.Top, token, output)
        // blocking query read = frame sync (no device-wait needed)
        let gpu = gpuQuery.GetResult((), reset = true)
        gpu.TotalMilliseconds

    let sw = Stopwatch()
    let csv = Text.StringBuilder()
    csv.AppendLine("nParts,k,frameMs,editMs,gpuMs") |> ignore

    // first frame compiles shaders + uploads everything — report, exclude
    sw.Restart()
    let _ = renderFrame ()
    Log.line "first frame (compile+upload): %.0f ms" sw.Elapsed.TotalMilliseconds
    if args.Heap then Log.line "heap buckets: %d (of %d ROs)" Heap.lastBucketCount n

    let sweepKs =
        match args.Ks with
        | Some ks -> ks
        | None ->
        if args.Churn then
            (mkSweep n |> List.filter (fun k -> k <= n / 10)) @ [ n / 10 ]
            |> List.distinct
        else mkSweep n
    if args.Orbit then
        // animate the camera around a STATIC scene (no edits); measure per-frame redraw cost
        for _ in 1 .. args.Warmup do renderFrame () |> ignore
        for f in 1 .. args.Frames do
            let ang = float f * 0.03
            let campos = center + V3d(cos ang * dist, sin ang * dist, dist * 0.3)
            let v = CameraView.lookAt campos center V3d.OOI |> CameraView.viewTrafo
            transact (fun () -> vpC.Value <- (v * proj).Forward |> M44f.op_Explicit)
            sw.Restart()
            let gpuMs = renderFrame ()
            csv.AppendLine(sprintf "%d,%d,%.3f,%.3f,%.3f" n 0 sw.Elapsed.TotalMilliseconds 0.0 gpuMs) |> ignore
        Log.line "orbit done"
    elif args.Trafo then
        // transform edit: rotate k parts' per-part trafo uniform; measure edit-to-stable + render
        let tks = match args.Ks with Some ks -> ks | None -> [1; 16; 256; 1024; n] |> List.filter (fun k -> k <= n) |> List.distinct
        for f in 1 .. args.Warmup + args.Frames do
            sw.Restart()
            let g = renderFrame ()
            if f > args.Warmup then csv.AppendLine(sprintf "%d,%d,%.3f,%.3f,%.3f" n 0 sw.Elapsed.TotalMilliseconds 0.0 g) |> ignore
        let mutable cur = 0
        for k in tks do
            sw.Restart()
            transact (fun () -> for _ in 1 .. k do (assembly.EditPart editOrder.[cur % editOrder.Length]; cur <- cur + 1))
            let _ = renderFrame ()
            let editMs = sw.Elapsed.TotalMilliseconds
            for f in 1 .. args.Warmup + args.Frames do
                sw.Restart()
                let g = renderFrame ()
                if f > args.Warmup then csv.AppendLine(sprintf "%d,%d,%.3f,%.3f,%.3f" n k sw.Elapsed.TotalMilliseconds (if f = args.Warmup + 1 then editMs else 0.0) g) |> ignore
            Log.line "trafo k=%d editMs=%.3f done" k editMs
    elif args.InPlace then
        // full unique scene up front, then SAME-COUNT in-place vertex edits of K parts/frame.
        transact (fun () -> buildFullDynamic ())
        for _ in 1 .. 30 do renderFrame () |> ignore   // pre-sweep warmup (symmetry with UE)
        Log.line "inplace: built %d unique parts up front" n
        let ipKs =
            match args.Ks with
            | Some ks -> ks
            | None -> [1; 4; 16; 64; 256; 1024] |> List.filter (fun k -> k <= n)
        for f in 1 .. args.Warmup + args.Frames do        // render baseline (k=0)
            sw.Restart()
            let gpuMs = renderFrame ()
            if f > args.Warmup then csv.AppendLine(sprintf "%d,%d,%.3f,%.3f,%.3f" n 0 sw.Elapsed.TotalMilliseconds 0.0 gpuMs) |> ignore
        for k in ipKs do
            sw.Restart()
            transact (fun () -> inPlaceEdit k)
            let _ = renderFrame ()                        // re-tessellate/upload + render edited frame (blocking)
            let editMs = sw.Elapsed.TotalMilliseconds     // edit-to-stable
            for f in 1 .. args.Warmup + args.Frames do
                sw.Restart()
                let gpuMs = renderFrame ()
                let frameMs = sw.Elapsed.TotalMilliseconds
                if f > args.Warmup then
                    csv.AppendLine(sprintf "%d,%d,%.3f,%.3f,%.3f" n k frameMs (if f = args.Warmup + 1 then editMs else 0.0) gpuMs) |> ignore
            Log.line "inplace k=%d editMs=%.3f done" k editMs
    elif args.Takeout then
        // cumulative take-out (mirrors UE): de-instance up to K parts ONCE, then
        // measure steady-state render frame time (no per-frame edit). editMs is the
        // one-time take-out cost, recorded on the first measured frame of each cell.
        for k in sweepKs do
            sw.Restart()
            transact (fun () -> takeOutUpTo k)
            let editMs = sw.Elapsed.TotalMilliseconds
            for f in 1 .. args.Warmup + args.Frames do
                sw.Restart()
                let gpuMs = renderFrame ()
                let frameMs = sw.Elapsed.TotalMilliseconds       // steady render-wall (incl GPU sync), no edit
                if f > args.Warmup then
                    csv.AppendLine(sprintf "%d,%d,%.3f,%.3f,%.3f" n takeoutCursor frameMs (if f = args.Warmup + 1 then editMs else 0.0) gpuMs) |> ignore
            Log.line "takeout k=%d (cursor=%d) editMs=%.1f done" k takeoutCursor editMs
    elif args.Add then
        // cumulatively ADD up to k brand-new unique parts; editMs = the incremental adds
        // for this cell, then steady render of the now-larger scene (population N+k).
        for _ in 1 .. 30 do renderFrame () |> ignore
        let mutable prevK = 0
        for k in sweepKs do
            System.GC.Collect() ; System.GC.WaitForPendingFinalizers() ; System.GC.Collect()
            let allocBefore = System.GC.GetTotalAllocatedBytes(true)
            sw.Restart()
            transact (fun () -> addUpTo k)
            let editMs = sw.Elapsed.TotalMilliseconds
            let allocBytes = System.GC.GetTotalAllocatedBytes(true) - allocBefore
            let delta = k - prevK
            let bytesPerAdd = if delta > 0 then allocBytes / int64 delta else allocBytes
            for f in 1 .. args.Warmup + args.Frames do
                sw.Restart()
                let gpuMs = renderFrame ()
                let frameMs = sw.Elapsed.TotalMilliseconds
                if f > args.Warmup then csv.AppendLine(sprintf "%d,%d,%.3f,%.3f,%.3f" (n + addCursor) addCursor frameMs (if f = args.Warmup + 1 then editMs else 0.0) gpuMs) |> ignore
            Log.line "add k=%d (+%d) editMs=%.3f alloc=%dKB (%dB/add) done" k delta editMs (allocBytes/1024L) bytesPerAdd
            prevK <- k
    elif args.Del then
        // cumulatively DELETE up to k existing parts; editMs = the incremental removals
        // for this cell, then steady render of the now-smaller scene (population N−k).
        for _ in 1 .. 30 do renderFrame () |> ignore
        let delKs = sweepKs |> List.filter (fun k -> k < n)
        for k in delKs do
            sw.Restart()
            transact (fun () -> delUpTo k)
            let editMs = sw.Elapsed.TotalMilliseconds
            for f in 1 .. args.Warmup + args.Frames do
                sw.Restart()
                let gpuMs = renderFrame ()
                let frameMs = sw.Elapsed.TotalMilliseconds
                if f > args.Warmup then csv.AppendLine(sprintf "%d,%d,%.3f,%.3f,%.3f" (n - delCursor) delCursor frameMs (if f = args.Warmup + 1 then editMs else 0.0) gpuMs) |> ignore
            Log.line "del k=%d (removed=%d) editMs=%.3f done" k delCursor editMs
    else
        for k in sweepKs do
            for f in 1 .. args.Warmup + args.Frames do
                sw.Restart()
                transact (fun () -> doEdits k)
                let editMs = sw.Elapsed.TotalMilliseconds
                sw.Restart()
                let gpuMs = renderFrame ()
                let frameMs = editMs + sw.Elapsed.TotalMilliseconds
                if f > args.Warmup then
                    csv.AppendLine(sprintf "%d,%d,%.3f,%.3f,%.3f" n k frameMs editMs gpuMs) |> ignore
            Log.line "k=%d done" k

    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath args.Out)) |> ignore
    File.WriteAllText(args.Out, csv.ToString())
    Log.line "wrote %s" args.Out

    // proof-of-render screenshot next to the CSV
    let img = colorTex.Download().AsPixImage<uint8>()
    let png = Path.ChangeExtension(args.Out, ".png")
    img.Save png
    Log.line "wrote %s" png
    0
