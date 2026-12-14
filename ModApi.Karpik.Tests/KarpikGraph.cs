using System.Collections.Frozen;
using Karpik.Engine.Shared.ECS.Scheduling;
using Karpik.Engine.Shared.Modding.Bindings;
using ModApi.Core;

// One fixed-update graph. Its owner holds the simulation gate across Update, reload and retirement.
internal sealed class KarpikGraph : IDisposable
{
    private readonly EcsUpdateScheduler _scheduler = new();
    private readonly List<ComponentQueryPreparer> _domains = [];
    public EcsUpdateSystemDescriptor[] Descriptors { get; }

    public KarpikGraph(ModSession session, FrozenDictionary<string, ScriptSystem> revision,
        ComponentQueryPreparer root, KarpikFields fields, double dt, Action<string>? onQuery = null,
        IEnumerable<string>? selected = null)
    {
        try
        {
            var systems = new List<KarpikSystem>();
            var ids = (selected ?? revision.Keys).Where(id => revision[id].Phase == "FixedUpdate").OrderDescending(StringComparer.Ordinal);
            foreach (var group in ids.GroupBy(id => id[..id.IndexOf(':')]))
            {
                var domain = root.CreateRevision();
                _domains.Add(domain);
                foreach (var id in group)
                    systems.Add(new KarpikSystem(session, id, domain, fields, dt, revision) { OnQuery = onQuery });
            }
            Descriptors = systems.Select(s => s.Descriptor).ToArray();
            _scheduler.InitializeInstances(systems.ToArray(), Descriptors, EcsUpdateSchedulerMode.Parallel, workerCount: 2);
            foreach (var domain in _domains) domain.ActivateRevision();
        }
        catch { Dispose(); throw; }
    }

    public void Update() => _scheduler.Update();
    public void Dispose()
    {
        _scheduler.Dispose();
        foreach (var domain in _domains) domain.Dispose();
    }
}
