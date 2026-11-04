using System;
using System.Collections.Generic;
using System.Linq;
using TestFramework.Azure.Configuration.SpecificConfigs;
using TestFramework.Azure.Identifier;
using TestFramework.Core.Exceptions;

namespace TestFramework.Container.Azure;

/// <summary>
/// Several Service Bus identifiers served by the Service Bus emulator, one per entity, declared in one place - with
/// the topology that creates them, when it is declared here too.
/// </summary>
/// <remarks>
/// <para>
/// A Service Bus identifier is one entity and its connection. An application that names many entities - one per
/// channel, each under its own settings key - would otherwise need a <see cref="DockerServiceBusDefinition"/> class
/// for every one of them. Each entity declared in <see cref="ConfigureEntities"/> is served exactly as such a class
/// would serve it: it names its queue, topic or subscription to the run, and receives the emulator's connection
/// string for the test process and for a container on the network.
/// </para>
/// <para>
/// Every entity is checked against the environment's combined topology while the run is planned, so a name the
/// topology does not create is refused before anything starts. An identifier declared here and by another
/// definition is refused when the second is included.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// internal sealed class OrdersBusEntities : DockerServiceBusEntitiesDefinition
/// {
///     protected override void ConfigureEntities(DockerServiceBusEntitiesBuilder entities) =&gt; entities
///         .Topic("orders-out", "orders-out")
///         .Subscription("billing-in", "orders-out", "billing")
///         .Queue("orders-errors", "orders-errors");
///
///     protected override void ConfigureServiceBusTopology(DockerServiceBusTopologyBuilder builder) =&gt; builder
///         .AddNamespace("sbemulatorns", ns =&gt; ns
///             .AddTopic("orders-out", topic =&gt; topic.AddSubscription("billing"))
///             .AddQueue("orders-errors"));
/// }
/// </code>
/// </example>
public abstract class DockerServiceBusEntitiesDefinition : DockerAzureDefinition
{
    /// <summary>
    /// Declares the identifiers, one entity each.
    /// </summary>
    /// <param name="entities">Collects the entities.</param>
    protected abstract void ConfigureEntities(DockerServiceBusEntitiesBuilder entities);

    /// <summary>
    /// Declares queues and topics of the emulator's topology, combined with every other definition's. The default
    /// declares none, for entities another definition's topology creates.
    /// </summary>
    /// <param name="builder">Collects the namespaces.</param>
    protected virtual void ConfigureServiceBusTopology(DockerServiceBusTopologyBuilder builder)
    {
    }

    /// <summary>
    /// The entities, each as the definition of its identifier.
    /// </summary>
    internal IReadOnlyList<DockerServiceBusDefinition> DeclaredEntities()
    {
        DockerServiceBusEntitiesBuilder entities = new(GetType().Name);
        ConfigureEntities(entities);
        return entities.Entities;
    }

    /// <summary>
    /// The topology this definition describes, or <see langword="null"/> when it describes none.
    /// </summary>
    internal ServiceBusTopologySource? GetTopologySource()
    {
        DockerServiceBusTopologyBuilder builder = new();
        ConfigureServiceBusTopology(builder);
        return builder.HasNamespaces ? ServiceBusTopologySource.FromTopology(builder.Build(), GetType().Name) : null;
    }
}

/// <summary>
/// Collects the entities of a <see cref="DockerServiceBusEntitiesDefinition"/>, each under the identifier it is
/// served as.
/// </summary>
public sealed class DockerServiceBusEntitiesBuilder
{
    private readonly string declaredBy;
    private readonly List<DeclaredServiceBusEntity> entities = [];

    internal DockerServiceBusEntitiesBuilder(string declaredBy) => this.declaredBy = declaredBy;

    internal IReadOnlyList<DockerServiceBusDefinition> Entities => entities;

    /// <summary>
    /// A queue, served as <paramref name="identifier"/>.
    /// </summary>
    /// <param name="identifier">The Service Bus identifier steps, configuration and app config maps use.</param>
    /// <param name="queueName">The queue.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="FrameworkConfigurationException"><paramref name="identifier"/> is declared twice.</exception>
    public DockerServiceBusEntitiesBuilder Queue(ServiceBusIdentifier identifier, string queueName)
        => Add(identifier, DockerServiceBusEndpoint.Queue(queueName));

    /// <summary>
    /// A topic, served as <paramref name="identifier"/> - the identifier an application sends to.
    /// </summary>
    /// <param name="identifier">The Service Bus identifier steps, configuration and app config maps use.</param>
    /// <param name="topicName">The topic.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="FrameworkConfigurationException"><paramref name="identifier"/> is declared twice.</exception>
    public DockerServiceBusEntitiesBuilder Topic(ServiceBusIdentifier identifier, string topicName)
        => Add(identifier, DockerServiceBusEndpoint.Topic(topicName));

    /// <summary>
    /// A subscription of a topic, served as <paramref name="identifier"/> - the identifier an application receives
    /// from.
    /// </summary>
    /// <param name="identifier">The Service Bus identifier steps, configuration and app config maps use.</param>
    /// <param name="topicName">The topic.</param>
    /// <param name="subscriptionName">The subscription of the topic.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="FrameworkConfigurationException"><paramref name="identifier"/> is declared twice.</exception>
    public DockerServiceBusEntitiesBuilder Subscription(ServiceBusIdentifier identifier, string topicName, string subscriptionName)
        => Add(identifier, DockerServiceBusEndpoint.TopicSubscription(topicName, subscriptionName));

    private DockerServiceBusEntitiesBuilder Add(ServiceBusIdentifier identifier, DockerServiceBusEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(identifier);

        if (entities.Any(entity => string.Equals(entity.Identifier, identifier, StringComparison.Ordinal)))
        {
            throw new FrameworkConfigurationException($"{declaredBy} declares the Service Bus identifier '{identifier}' twice.")
            {
                RecoverySteps = ["One identifier is one entity: give each entity an identifier of its own."],
            };
        }

        entities.Add(new DeclaredServiceBusEntity(identifier, endpoint, declaredBy));
        return this;
    }
}

/// <summary>
/// One entity of a <see cref="DockerServiceBusEntitiesDefinition"/>, as the definition of its identifier - so it is
/// served, declared to the run, and checked against the topology by the same paths as any Service Bus definition.
/// </summary>
internal sealed class DeclaredServiceBusEntity(ServiceBusIdentifier identifier, DockerServiceBusEndpoint endpoint, string declaredBy) : DockerServiceBusDefinition
{
    public override ServiceBusIdentifier Identifier => identifier;

    /// <summary>The definition that declared the entity, for messages.</summary>
    internal string DeclaredBy => declaredBy;

    // The connection string is the emulator's: it publishes one for every served identifier when it starts.
    protected override ServiceBusConfig? CreateDefaultConfig() => BuildConfig("", endpoint);
}
