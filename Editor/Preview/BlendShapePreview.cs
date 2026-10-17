using System.Threading.Tasks;
using nadena.dev.ndmf.preview;

namespace Aoyon.FaceTune.Preview;

internal abstract class BlendShapePreviewFilter : IRenderFilter
{
    private readonly Dictionary<SkinnedMeshRenderer, Node> _currentNodes = new();

    public abstract ImmutableList<RenderGroup> GetTargetGroups(ComputeContext context);

    public Task<IRenderFilterNode> Instantiate(
        RenderGroup group,
        IEnumerable<(Renderer, Renderer)> proxyPairs,
        ComputeContext context)
    {
        try
        {
            var pair = proxyPairs.Single();
            if (pair.Item1 is not SkinnedMeshRenderer original || pair.Item2 is not SkinnedMeshRenderer proxy)
            {
                throw new Exception("SkinnedMeshRenderer not found");
            }

            return Node.Create(this, group, original, proxy, context);
        }
        catch (Exception e)
        {
            Debug.LogException(e);
            return Task.FromResult<IRenderFilterNode>(new EmptyNode(RenderAspects.Shapes));
        }
    }

    protected abstract BlendShapeApply[] GetLayers(
        RenderGroup group,
        SkinnedMeshRenderer original,
        ComputeContext context);

    protected bool TrySetDirectly(SkinnedMeshRenderer renderer, int layerIndex, BlendShapeApply layer)
    {
        if (!_currentNodes.TryGetValue(renderer, out var node))
        {
            return false;
        }
        if (node.Disposed)
        {
            _currentNodes.Remove(renderer);
            return false;
        }

        node.SetDirectly(layerIndex, layer);
        return true;
    }

    private sealed class Node : IRenderFilterNode
    {
        public RenderAspects WhatChanged { get; private set; } = RenderAspects.Shapes;

        private readonly BlendShapePreviewFilter _owner;
        private readonly RenderGroup _group;
        private readonly SkinnedMeshRenderer _original;
        private readonly ComputeContext _selfContext;
        private readonly BlendShapeApply[] _layers;
        private readonly int _blendShapeCount;
        private readonly PooledObject<List<string>> _blendShapeNames;
        private readonly PooledObject<List<float>> _blendShapeWeights;
        private readonly PooledObject<List<float>> _blendShapeOpacities;
        private readonly PooledObject<List<bool>> _shouldApply;
        private bool _compositionDirty;

        public bool Disposed { get; private set; }

        private Node(
            BlendShapePreviewFilter owner,
            RenderGroup group,
            SkinnedMeshRenderer original,
            SkinnedMeshRenderer proxy,
            ComputeContext context)
        {
            _owner = owner;
            _group = group;
            _original = original;
            _selfContext = new ComputeContext(nameof(BlendShapePreviewFilter) + ".Node");
            _layers = owner.GetLayers(group, original, _selfContext).ToArray();

            var mesh = proxy.sharedMesh.DestroyedAsNull()
                ?? throw new ArgumentException("Renderer has no mesh.", nameof(proxy));

            _blendShapeCount = mesh.blendShapeCount;
            _blendShapeNames = ListPool<string>.Get(out var names);
            for (int i = 0; i < _blendShapeCount; i++)
                names.Add(mesh.GetBlendShapeName(i));
            _blendShapeWeights = ListPool<float>.Get(out _);
            _blendShapeOpacities = ListPool<float>.Get(out _);
            _shouldApply = ListPool<bool>.Get(out _);
            _compositionDirty = true;
            _selfContext.Invalidates(context);
        }

        public static Task<IRenderFilterNode> Create(
            BlendShapePreviewFilter owner,
            RenderGroup group,
            SkinnedMeshRenderer original,
            SkinnedMeshRenderer proxy,
            ComputeContext context)
        {
            try
            {
                var node = new Node(owner, group, original, proxy, context);
                owner._currentNodes[original] = node;
                return Task.FromResult<IRenderFilterNode>(node);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                return Task.FromResult<IRenderFilterNode>(new EmptyNode(RenderAspects.Shapes));
            }
        }

        public void SetDirectly(int layerIndex, BlendShapeApply layer)
        {
            _layers[layerIndex] = layer;
            _compositionDirty = true;
        }

        private void Recompose()
        {
            var names = _blendShapeNames.Value;
            var weights = _blendShapeWeights.Value;
            var opacities = _blendShapeOpacities.Value;
            var shouldApply = _shouldApply.Value;
            weights.Clear();
            opacities.Clear();
            shouldApply.Clear();

            for (int i = 0; i < _blendShapeCount; i++)
            {
                var weight = 0f;
                var opacity = 0f;
                foreach (var layer in _layers)
                {
                    if (!layer.TryGetWeight(names[i], out var layerWeight)) continue;
                    var layerOpacity = Mathf.Clamp01(layer.Opacity);
                    if (layerOpacity <= 0f) continue;

                    // レイヤー列を単一の Lerp(upstream, weight, opacity) として保持する。
                    var remainingWeight = (1f - layerOpacity) * opacity * weight;
                    var layerContribution = layerOpacity * layerWeight;
                    var combinedOpacity = opacity + layerOpacity * (1f - opacity);
                    weight = (remainingWeight + layerContribution) / combinedOpacity;
                    opacity = combinedOpacity;
                }
                weights.Add(weight);
                opacities.Add(opacity);
                shouldApply.Add(opacity > 0f);
            }
            _compositionDirty = false;
        }

        public void OnFrame(Renderer original, Renderer proxy)
        {
            if (proxy is SkinnedMeshRenderer smr)
                OnFrameInternal(smr);
        }

        private void OnFrameInternal(SkinnedMeshRenderer proxy)
        {
            if (Disposed || !proxy.enabled) return;
            if (_compositionDirty) Recompose();

            var weights = _blendShapeWeights.Value;
            var opacities = _blendShapeOpacities.Value;
            var shouldApply = _shouldApply.Value;
            for (int i = 0; i < _blendShapeCount; i++)
            {
                if (!shouldApply[i]) continue;
                var opacity = opacities[i];
                var weight = opacity >= 1f
                    ? weights[i]
                    : Mathf.Lerp(proxy.GetBlendShapeWeight(i), weights[i], opacity);
                proxy.SetBlendShapeWeight(i, weight);
            }
        }

        public Task<IRenderFilterNode> Refresh(
            IEnumerable<(Renderer, Renderer)> proxyPairs,
            ComputeContext context,
            RenderAspects updatedAspects)
        {
            if (!_selfContext.IsInvalidated && (updatedAspects & RenderAspects.Mesh) == 0)
            {
                _selfContext.Invalidates(context);
                WhatChanged = 0;
                return Task.FromResult<IRenderFilterNode>(this);
            }

            var proxy = (SkinnedMeshRenderer)proxyPairs.Single().Item2;
            return Create(_owner, _group, _original, proxy, context);
        }

        public void Dispose()
        {
            _blendShapeNames.Dispose();
            _blendShapeWeights.Dispose();
            _blendShapeOpacities.Dispose();
            _shouldApply.Dispose();
            Disposed = true;
        }
    }

    private sealed class EmptyNode : IRenderFilterNode
    {
        public RenderAspects WhatChanged { get; }

        public EmptyNode(RenderAspects aspects)
        {
            WhatChanged = aspects;
        }

        public void OnFrame(Renderer original, Renderer proxy) { }
    }
}
