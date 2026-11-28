using GearQueue.Producer;

namespace GearQueue.DependencyInjection;

public interface IProducerFactory
{
    IProducer? Get(string name = "default");

    IProducer GetRequired(string name);
}

public class ProducerFactory(IEnumerable<INamedProducer> producerInstances, IProducer? defaultProducer = null) : IProducerFactory
{
    private const string DefaultName = "default";

    private readonly Dictionary<string, IProducer> _producers = BuildLookup(producerInstances, defaultProducer);

    private static Dictionary<string, IProducer> BuildLookup(IEnumerable<INamedProducer> named, IProducer? defaultProducer)
    {
        var producers = named.ToDictionary(x => x.Name, IProducer (x) => x);

        // The default producer (AddProducer) is registered as IProducer, not as a named producer
        if (defaultProducer is not null)
        {
            producers.TryAdd(DefaultName, defaultProducer);
        }

        return producers;
    }

    public IProducer? Get(string name = DefaultName)
    {
        return _producers.GetValueOrDefault(name);
    }

    public IProducer GetRequired(string name = DefaultName)
    {
        return _producers.TryGetValue(name, out var producer) 
            ? producer 
            : throw new InvalidOperationException($"No service registered with name '{name}'");
    }
}