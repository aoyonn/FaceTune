using nadena.dev.ndmf.preview;

namespace Aoyon.FaceTune.Preview;

internal sealed class DirectBlendShapePreviewLayer
{
    private readonly Func<ComputeContext, AvatarContext[]> _getTargets;
    private readonly Action<SkinnedMeshRenderer, BlendShapeApply> _write;

    internal DirectBlendShapePreviewLayer(
        Func<ComputeContext, AvatarContext[]> getTargets,
        Action<SkinnedMeshRenderer, BlendShapeApply> write)
    {
        _getTargets = getTargets;
        _write = write;
    }

    internal AvatarContext[] GetTargets(ComputeContext context)
    {
        return _getTargets(context);
    }

    internal void Set(SkinnedMeshRenderer renderer, BlendShapeApply apply)
    {
        _write(renderer, apply);
    }

    internal void Clear(SkinnedMeshRenderer renderer)
    {
        Set(renderer, BlendShapeApply.Empty);
    }
}

internal sealed class DirectBlendShapePreview : BlendShapePreviewFilter
{
    internal static DirectBlendShapePreview Instance { get; } = new();

    private readonly Dictionary<SkinnedMeshRenderer, BlendShapeApply[]> _directStates = new();
    private readonly PropCache<int, AvatarContext[]> _targets = new( $"{nameof(DirectBlendShapePreview)}:{nameof(_targets)}",
        CollectTargets, (a, b) => a.SequenceEqual(b));
    private readonly PublishedValue<int> _instantiatingTrigger = new(0, $"{nameof(DirectBlendShapePreview)}.{nameof(_instantiatingTrigger)}");
    private int _layerCount;

    public SelectedShapesPreview Selected { get; }
    public EditingShapesPreview Editing { get; }

    private DirectBlendShapePreview()
    {
        var expression = CreateLayer();
        var eyeBlink = CreateLayer();
        var lipSyncCanceller = CreateLayer();
        var lipSyncViseme = CreateLayer();
        var editingBackground = CreateLayer();
        var editing = CreateLayer();
        var editingHover = CreateLayer();

        Selected = new SelectedShapesPreview(
            expression,
            eyeBlink,
            lipSyncCanceller,
            lipSyncViseme);
        Editing = new EditingShapesPreview(
            editingBackground,
            editing,
            editingHover,
            Selected);
    }

    private DirectBlendShapePreviewLayer CreateLayer()
    {
        var layerIndex = _layerCount++;
        return new DirectBlendShapePreviewLayer(
            GetTargets,
            (renderer, apply) => Write(layerIndex, renderer, apply));
    }

    private void Write(
        int layerIndex,
        SkinnedMeshRenderer renderer,
        BlendShapeApply layer)
    {
        var state = GetOrCreateState(renderer);
        if (state[layerIndex].Equals(layer)) return;
        state[layerIndex] = layer;

        if (TrySetDirectly(renderer, layerIndex, layer))
        {
            SceneView.RepaintAll();
        }
        else
        {
            _instantiatingTrigger.Value++;
        }
    }

    private BlendShapeApply[] GetOrCreateState(SkinnedMeshRenderer renderer)
    {
        if (_directStates.TryGetValue(renderer, out var state)) return state;

        state = new BlendShapeApply[_layerCount];
        Array.Fill(state, BlendShapeApply.Empty);
        _directStates.Add(renderer, state);
        return state;
    }

    private AvatarContext[] GetTargets(ComputeContext context)
    {
        return _targets.Get(context, 0);
    }

    // FaceTuneのコンポーネントがあれば常に対象とする
    private static AvatarContext[] CollectTargets(ComputeContext context, int fixedValue)
    {
        using var _targets = ListPool<AvatarContext>.Get(out var targets);
        foreach (var root in context.GetAvatarRoots())
        {
            if (!AvatarContext.TryGet(root, out var avatar, out _, context)) continue;
            if (context.GetComponentsInChildren<FaceTuneTagComponent>(root, true).Length == 0) continue;
            targets.Add(avatar);
        }
        return targets.ToArray();
    }

    public override ImmutableList<RenderGroup> GetTargetGroups(ComputeContext context)
    {
        var targets = GetTargets(context);

        foreach (var renderer in _directStates.Keys.ToList())
        {
            if (targets.All(target => target.FaceRenderer != renderer))
            {
                _directStates.Remove(renderer);
            }
        }

        return targets.Select(t => RenderGroup.For(t.FaceRenderer)).ToImmutableList();
    }

    protected override BlendShapeApply[] GetLayers(
        RenderGroup group,
        SkinnedMeshRenderer original,
        ComputeContext context)
    {
        context.Observe(_instantiatingTrigger);
        return GetOrCreateState(original);
    }
}
