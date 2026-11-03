using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TestFramework.Core.Exceptions;
using TestFramework.Core.Logging;
using Testcontainers.ServiceBus;

namespace TestFramework.Container.Azure;

/// <summary>
/// Declares the Service Bus emulator topology (namespaces, queues, topics, subscriptions and their rules) in code
/// instead of a config file.
/// </summary>
/// <remarks>
/// Covers everything the emulator's config file can say. A setting left unset is not written, so the emulator applies
/// its own default; <c>TopologyConfigPath</c> remains for a config file kept as it is.
/// </remarks>
public sealed class DockerServiceBusTopologyBuilder
{
    private readonly List<ServiceBusEmulatorNamespaceDefinition> _namespaces = [];
    private ServiceBusEmulatorLogging? _logging;

    /// <summary>
    /// Adds an empty namespace.
    /// </summary>
    /// <remarks>Uses <c>null</c> for <c>configure</c>; a longer overload states it.</remarks>
    /// <param name="name">The namespace name; must not be empty.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusTopologyBuilder AddNamespace(string name)
        => this.AddNamespace(name, null);

    /// <summary>
    /// Adds a namespace and lets <paramref name="configure"/> declare its queues and topics.
    /// </summary>
    /// <param name="name">The namespace name; must not be empty.</param>
    /// <param name="configure">Declares the namespace's entities, or <c>null</c> for an empty namespace.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusTopologyBuilder AddNamespace(string name, Action<DockerServiceBusNamespaceBuilder>? configure)
    {
        DockerServiceBusNamespaceBuilder builder = new(name);
        if (_namespaces.Exists(existing => TopologyNames.Same(existing.Name, name)))
            throw TopologyNames.DeclaredTwice($"Namespace '{name}'", "this topology");

        configure?.Invoke(builder);
        _namespaces.Add(builder.Build());
        return this;
    }

    /// <summary>
    /// Where the emulator writes its own log. Left unset, it logs to the console, the emulator's own default.
    /// </summary>
    /// <remarks>
    /// Unset by default rather than <see cref="ServiceBusEmulatorLogging.Console"/>: the topologies of several
    /// definitions are united, and one that says nothing about logging must not disagree with one that does.
    /// </remarks>
    /// <param name="logging">The emulator's log target.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusTopologyBuilder Logging(ServiceBusEmulatorLogging logging)
    {
        _logging = logging;
        return this;
    }

    internal bool HasNamespaces => _namespaces.Count > 0;

    internal ServiceBusEmulatorTopologyDefinition Build()
    {
        if (_namespaces.Count == 0)
            throw new FrameworkConfigurationException("A Service Bus emulator topology must declare at least one namespace.");

        return new ServiceBusEmulatorTopologyDefinition(new ServiceBusEmulatorUserConfigDefinition(
            [.. _namespaces],
            _logging is { } logging ? new ServiceBusEmulatorLoggingDefinition(logging.ToString()) : null));
    }
}

/// <summary>
/// Where the Service Bus emulator writes its own log.
/// </summary>
public enum ServiceBusEmulatorLogging
{
    /// <summary>To the container's console, where <c>docker logs</c> shows it.</summary>
    Console,

    /// <summary>To a file inside the container.</summary>
    File,
}

/// <summary>
/// Declares the queues and topics of one Service Bus emulator namespace.
/// </summary>
public sealed class DockerServiceBusNamespaceBuilder
{
    private readonly string _name;
    private readonly List<ServiceBusEmulatorQueueDefinition> _queues = [];
    private readonly List<ServiceBusEmulatorTopicDefinition> _topics = [];

    internal DockerServiceBusNamespaceBuilder(string name)
    {
        _name = TopologyNames.Require(name, "Namespace");
    }

    /// <summary>
    /// Adds a queue with the emulator's default settings to the namespace.
    /// </summary>
    /// <remarks>Uses <c>null</c> for <c>configure</c>; a longer overload states it.</remarks>
    /// <param name="name">The queue name; must not be empty.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusNamespaceBuilder AddQueue(string name)
        => this.AddQueue(name, null);

    /// <summary>
    /// Adds a queue to the namespace and lets <paramref name="configure"/> set its properties.
    /// </summary>
    /// <param name="name">The queue name; must not be empty.</param>
    /// <param name="configure">Sets the queue's properties, or <c>null</c> for the emulator's defaults.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusNamespaceBuilder AddQueue(string name, Action<DockerServiceBusQueueBuilder>? configure)
    {
        DockerServiceBusQueueBuilder builder = new(TopologyNames.Require(name, "Queue"));
        RefuseTaken(name);
        configure?.Invoke(builder);
        _queues.Add(builder.Build());
        return this;
    }

    /// <summary>
    /// Adds a topic without subscriptions to the namespace.
    /// </summary>
    /// <remarks>Uses <c>null</c> for <c>configure</c>; a longer overload states it.</remarks>
    /// <param name="name">The topic name; must not be empty.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusNamespaceBuilder AddTopic(string name)
        => this.AddTopic(name, null);

    /// <summary>
    /// Adds a topic to the namespace and lets <paramref name="configure"/> set its properties and subscriptions.
    /// </summary>
    /// <param name="name">The topic name; must not be empty.</param>
    /// <param name="configure">Declares the topic's properties and subscriptions, or <c>null</c> for none.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusNamespaceBuilder AddTopic(string name, Action<DockerServiceBusTopicBuilder>? configure)
    {
        DockerServiceBusTopicBuilder builder = new(name);
        RefuseTaken(name);
        configure?.Invoke(builder);
        _topics.Add(builder.Build());
        return this;
    }

    /// <summary>
    /// Refuses a name a queue or topic of this namespace already has.
    /// </summary>
    /// <remarks>
    /// Queues and topics share one set of names in a namespace, compared without regard to case. The emulator refuses
    /// such a topology when it starts, which used to be the first anyone heard of it.
    /// </remarks>
    private void RefuseTaken(string name)
    {
        if (TopologyNames.EntityNamed(name, _queues, _topics) is { } taken)
            throw TopologyNames.DeclaredTwice(taken, $"namespace '{_name}'");
    }

    internal ServiceBusEmulatorNamespaceDefinition Build()
    {
        return new ServiceBusEmulatorNamespaceDefinition(_name, [.. _queues], [.. _topics]);
    }
}

/// <summary>
/// Sets the properties of one Service Bus emulator queue. Each setting left unset keeps the emulator's default.
/// </summary>
public sealed class DockerServiceBusQueueBuilder
{
    private readonly string _name;
    private ServiceBusEmulatorQueueProperties _properties = new();

    internal DockerServiceBusQueueBuilder(string name)
    {
        _name = name;
    }

    /// <summary>Moves a message that expires to the dead-letter queue instead of dropping it.</summary>
    /// <param name="value">Whether expired messages are dead-lettered.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusQueueBuilder DeadLetteringOnMessageExpiration(bool value) { _properties = _properties with { DeadLetteringOnMessageExpiration = value }; return this; }

    /// <summary>How long a message lives when its sender sets no time to live.</summary>
    /// <param name="value">The time to live.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusQueueBuilder DefaultMessageTimeToLive(TimeSpan value) { _properties = _properties with { DefaultMessageTimeToLive = value }; return this; }

    /// <summary>How far back duplicate detection looks.</summary>
    /// <param name="value">The window.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusQueueBuilder DuplicateDetectionHistoryTimeWindow(TimeSpan value) { _properties = _properties with { DuplicateDetectionHistoryTimeWindow = value }; return this; }

    /// <summary>The entity dead-lettered messages are forwarded to.</summary>
    /// <param name="entityName">The queue or topic name.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusQueueBuilder ForwardDeadLetteredMessagesTo(string entityName) { _properties = _properties with { ForwardDeadLetteredMessagesTo = TopologyNames.Require(entityName, "Forwarding target") }; return this; }

    /// <summary>The entity every message is forwarded to.</summary>
    /// <param name="entityName">The queue or topic name.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusQueueBuilder ForwardTo(string entityName) { _properties = _properties with { ForwardTo = TopologyNames.Require(entityName, "Forwarding target") }; return this; }

    /// <summary>How long a received message stays locked to its receiver.</summary>
    /// <param name="value">The lock duration.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusQueueBuilder LockDuration(TimeSpan value) { _properties = _properties with { LockDuration = value }; return this; }

    /// <summary>How often a message is delivered before it is dead-lettered.</summary>
    /// <param name="value">The delivery count; at least 1.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusQueueBuilder MaxDeliveryCount(int value) { _properties = _properties with { MaxDeliveryCount = TopologyNames.RequirePositive(value) }; return this; }

    /// <summary>Whether the queue detects duplicate messages.</summary>
    /// <param name="value">Whether duplicates are detected.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusQueueBuilder RequiresDuplicateDetection(bool value) { _properties = _properties with { RequiresDuplicateDetection = value }; return this; }

    /// <summary>Whether the queue is session-aware.</summary>
    /// <param name="value">Whether sessions are required.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusQueueBuilder RequiresSession(bool value) { _properties = _properties with { RequiresSession = value }; return this; }

    internal ServiceBusEmulatorQueueDefinition Build() => new(_name, _properties.OrNullWhenUnset());
}

/// <summary>
/// Declares the properties and subscriptions of one Service Bus emulator topic. Each setting left unset keeps the
/// emulator's default.
/// </summary>
public sealed class DockerServiceBusTopicBuilder
{
    private readonly string _name;
    private readonly List<ServiceBusEmulatorSubscriptionDefinition> _subscriptions = [];
    private ServiceBusEmulatorTopicProperties _properties = new();

    internal DockerServiceBusTopicBuilder(string name)
    {
        _name = TopologyNames.Require(name, "Topic");
    }

    /// <summary>How long a message lives when its sender sets no time to live.</summary>
    /// <param name="value">The time to live.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusTopicBuilder DefaultMessageTimeToLive(TimeSpan value) { _properties = _properties with { DefaultMessageTimeToLive = value }; return this; }

    /// <summary>How far back duplicate detection looks.</summary>
    /// <param name="value">The window.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusTopicBuilder DuplicateDetectionHistoryTimeWindow(TimeSpan value) { _properties = _properties with { DuplicateDetectionHistoryTimeWindow = value }; return this; }

    /// <summary>Whether the topic detects duplicate messages.</summary>
    /// <param name="value">Whether duplicates are detected.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusTopicBuilder RequiresDuplicateDetection(bool value) { _properties = _properties with { RequiresDuplicateDetection = value }; return this; }

    /// <summary>
    /// Adds a subscription with the emulator's default settings that receives every message.
    /// </summary>
    /// <remarks>Uses <c>null</c> for <c>configure</c>; a longer overload states it.</remarks>
    /// <param name="name">The subscription name; must not be empty.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusTopicBuilder AddSubscription(string name)
        => this.AddSubscription(name, null);

    /// <summary>
    /// Adds a subscription and lets <paramref name="configure"/> set its properties and rules.
    /// </summary>
    /// <param name="name">The subscription name; must not be empty.</param>
    /// <param name="configure">Sets the subscription's properties and rules, or <c>null</c> for none.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusTopicBuilder AddSubscription(string name, Action<DockerServiceBusSubscriptionBuilder>? configure)
    {
        DockerServiceBusSubscriptionBuilder builder = new(TopologyNames.Require(name, "Subscription"));
        if (_subscriptions.Exists(existing => TopologyNames.Same(existing.Name, name)))
            throw TopologyNames.DeclaredTwice($"Subscription '{name}'", $"topic '{_name}'");

        configure?.Invoke(builder);
        _subscriptions.Add(builder.Build());
        return this;
    }

    internal ServiceBusEmulatorTopicDefinition Build()
    {
        return new ServiceBusEmulatorTopicDefinition(_name, _properties.OrNullWhenUnset(), [.. _subscriptions]);
    }
}

/// <summary>
/// Sets the properties and rules of one Service Bus emulator subscription. Each setting left unset keeps the
/// emulator's default; a subscription without rules receives every message.
/// </summary>
public sealed class DockerServiceBusSubscriptionBuilder
{
    private readonly string _name;
    private readonly List<ServiceBusEmulatorRuleDefinition> _rules = [];
    private ServiceBusEmulatorSubscriptionProperties _properties = new();

    internal DockerServiceBusSubscriptionBuilder(string name)
    {
        _name = name;
    }

    /// <summary>Moves a message that expires to the dead-letter queue instead of dropping it.</summary>
    /// <param name="value">Whether expired messages are dead-lettered.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusSubscriptionBuilder DeadLetteringOnMessageExpiration(bool value) { _properties = _properties with { DeadLetteringOnMessageExpiration = value }; return this; }

    /// <summary>How long a message lives when its sender sets no time to live.</summary>
    /// <param name="value">The time to live.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusSubscriptionBuilder DefaultMessageTimeToLive(TimeSpan value) { _properties = _properties with { DefaultMessageTimeToLive = value }; return this; }

    /// <summary>The entity dead-lettered messages are forwarded to.</summary>
    /// <param name="entityName">The queue or topic name.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusSubscriptionBuilder ForwardDeadLetteredMessagesTo(string entityName) { _properties = _properties with { ForwardDeadLetteredMessagesTo = TopologyNames.Require(entityName, "Forwarding target") }; return this; }

    /// <summary>The entity every message is forwarded to.</summary>
    /// <param name="entityName">The queue or topic name.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusSubscriptionBuilder ForwardTo(string entityName) { _properties = _properties with { ForwardTo = TopologyNames.Require(entityName, "Forwarding target") }; return this; }

    /// <summary>How long a received message stays locked to its receiver.</summary>
    /// <param name="value">The lock duration.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusSubscriptionBuilder LockDuration(TimeSpan value) { _properties = _properties with { LockDuration = value }; return this; }

    /// <summary>How often a message is delivered before it is dead-lettered.</summary>
    /// <param name="value">The delivery count; at least 1.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusSubscriptionBuilder MaxDeliveryCount(int value) { _properties = _properties with { MaxDeliveryCount = TopologyNames.RequirePositive(value) }; return this; }

    /// <summary>Whether the subscription is session-aware.</summary>
    /// <param name="value">Whether sessions are required.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusSubscriptionBuilder RequiresSession(bool value) { _properties = _properties with { RequiresSession = value }; return this; }

    /// <summary>
    /// Adds a rule that admits the messages a SQL expression matches.
    /// </summary>
    /// <remarks>Uses <c>null</c> for <c>action</c>; the other overload states it.</remarks>
    /// <param name="ruleName">The rule's name; unique within the subscription.</param>
    /// <param name="sqlExpression">The filter, for example <c>channel = 'mail'</c>.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusSubscriptionBuilder SqlFilter(string ruleName, string sqlExpression)
        => this.SqlFilter(ruleName, sqlExpression, null);

    /// <summary>
    /// Adds a rule that admits the messages a SQL expression matches, and changes them with an action.
    /// </summary>
    /// <param name="ruleName">The rule's name; unique within the subscription.</param>
    /// <param name="sqlExpression">The filter, for example <c>channel = 'mail'</c>.</param>
    /// <param name="action">A SQL action applied to admitted messages, for example <c>SET sys.To = 'x'</c>, or <c>null</c>.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusSubscriptionBuilder SqlFilter(string ruleName, string sqlExpression, string? action)
    {
        AddRule(ruleName, new ServiceBusEmulatorRuleProperties(
            "Sql",
            new ServiceBusEmulatorSqlFilterDefinition(TopologyNames.Require(sqlExpression, "SQL filter expression")),
            null,
            Action(action)));
        return this;
    }

    /// <summary>
    /// Adds a rule that admits the messages whose system and application properties match.
    /// </summary>
    /// <remarks>Uses <c>null</c> for <c>action</c>; the other overload states it.</remarks>
    /// <param name="ruleName">The rule's name; unique within the subscription.</param>
    /// <param name="configure">Declares the values a message has to carry.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusSubscriptionBuilder CorrelationFilter(string ruleName, Action<DockerServiceBusCorrelationFilterBuilder> configure)
        => this.CorrelationFilter(ruleName, configure, null);

    /// <summary>
    /// Adds a rule that admits the messages whose system and application properties match, and changes them with an
    /// action.
    /// </summary>
    /// <param name="ruleName">The rule's name; unique within the subscription.</param>
    /// <param name="configure">Declares the values a message has to carry.</param>
    /// <param name="action">A SQL action applied to admitted messages, or <c>null</c>.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusSubscriptionBuilder CorrelationFilter(string ruleName, Action<DockerServiceBusCorrelationFilterBuilder> configure, string? action)
    {
        ArgumentNullException.ThrowIfNull(configure);
        DockerServiceBusCorrelationFilterBuilder builder = new();
        configure(builder);
        AddRule(ruleName, new ServiceBusEmulatorRuleProperties("Correlation", null, builder.Build(ruleName), Action(action)));
        return this;
    }

    private void AddRule(string ruleName, ServiceBusEmulatorRuleProperties properties)
    {
        TopologyNames.Require(ruleName, "Rule");
        if (_rules.Exists(rule => rule.Name == ruleName))
            throw new FrameworkConfigurationException($"Subscription '{_name}' declares rule '{ruleName}' twice.")
            {
                RecoverySteps = ["Give every rule of a subscription its own name."],
            };

        _rules.Add(new ServiceBusEmulatorRuleDefinition(ruleName, properties));
    }

    private static ServiceBusEmulatorActionDefinition? Action(string? action)
        => action is null ? null : new ServiceBusEmulatorActionDefinition(TopologyNames.Require(action, "Rule action"));

    internal ServiceBusEmulatorSubscriptionDefinition Build()
    {
        return new ServiceBusEmulatorSubscriptionDefinition(_name, _properties.OrNullWhenUnset(), _rules.Count == 0 ? null : [.. _rules]);
    }
}

/// <summary>
/// Declares what a correlation filter matches. Every value set has to match; a value left unset matches anything.
/// </summary>
public sealed class DockerServiceBusCorrelationFilterBuilder
{
    private ServiceBusEmulatorCorrelationFilterDefinition _filter = new();
    private readonly SortedDictionary<string, string> _properties = new(StringComparer.Ordinal);

    internal DockerServiceBusCorrelationFilterBuilder()
    {
    }

    /// <summary>Matches the message's content type.</summary>
    /// <param name="value">The value to match.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusCorrelationFilterBuilder ContentType(string value) { _filter = _filter with { ContentType = value }; return this; }

    /// <summary>Matches the message's correlation id.</summary>
    /// <param name="value">The value to match.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusCorrelationFilterBuilder CorrelationId(string value) { _filter = _filter with { CorrelationId = value }; return this; }

    /// <summary>Matches the message's label (its subject).</summary>
    /// <param name="value">The value to match.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusCorrelationFilterBuilder Label(string value) { _filter = _filter with { Label = value }; return this; }

    /// <summary>Matches the message's id.</summary>
    /// <param name="value">The value to match.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusCorrelationFilterBuilder MessageId(string value) { _filter = _filter with { MessageId = value }; return this; }

    /// <summary>Matches the message's reply-to address.</summary>
    /// <param name="value">The value to match.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusCorrelationFilterBuilder ReplyTo(string value) { _filter = _filter with { ReplyTo = value }; return this; }

    /// <summary>Matches the message's reply-to session id.</summary>
    /// <param name="value">The value to match.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusCorrelationFilterBuilder ReplyToSessionId(string value) { _filter = _filter with { ReplyToSessionId = value }; return this; }

    /// <summary>Matches the message's session id.</summary>
    /// <param name="value">The value to match.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusCorrelationFilterBuilder SessionId(string value) { _filter = _filter with { SessionId = value }; return this; }

    /// <summary>Matches the message's to address.</summary>
    /// <param name="value">The value to match.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusCorrelationFilterBuilder To(string value) { _filter = _filter with { To = value }; return this; }

    /// <summary>Matches an application property of the message.</summary>
    /// <param name="key">The property name.</param>
    /// <param name="value">The value to match.</param>
    /// <returns>This builder for chaining.</returns>
    public DockerServiceBusCorrelationFilterBuilder Property(string key, string value)
    {
        _properties[TopologyNames.Require(key, "Application property")] = value;
        return this;
    }

    internal ServiceBusEmulatorCorrelationFilterDefinition Build(string ruleName)
    {
        if (_filter == new ServiceBusEmulatorCorrelationFilterDefinition() && _properties.Count == 0)
            throw new FrameworkConfigurationException($"Correlation filter '{ruleName}' matches nothing in particular, so it would admit every message.")
            {
                RecoverySteps = ["Set at least one value to match, or leave the rule out: a subscription without rules receives every message."],
            };

        return _filter with { Properties = _properties.Count == 0 ? null : new SortedDictionary<string, string>(_properties, StringComparer.Ordinal) };
    }
}

internal static class TopologyNames
{
    internal static string Require(string name, string kind)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException($"{kind} name must not be empty.", nameof(name));

        return name;
    }

    /// <summary>
    /// Whether two entity names are one name to the emulator, which ignores case.
    /// </summary>
    internal static bool Same(string left, string right)
        => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The queue or topic that already has <paramref name="name"/>, described for a refusal, or <c>null</c>.
    /// </summary>
    internal static string? EntityNamed(string name, IEnumerable<ServiceBusEmulatorQueueDefinition> queues, IEnumerable<ServiceBusEmulatorTopicDefinition> topics)
    {
        foreach (ServiceBusEmulatorQueueDefinition queue in queues)
        {
            if (Same(queue.Name, name))
                return $"Queue '{queue.Name}'";
        }

        foreach (ServiceBusEmulatorTopicDefinition topic in topics)
        {
            if (Same(topic.Name, name))
                return $"Topic '{topic.Name}'";
        }

        return null;
    }

    internal static FrameworkConfigurationException DeclaredTwice(string what, string where)
        => new($"{what} is declared twice in {where}. The emulator refuses a topology that names an entity twice, comparing names without regard to case, and a queue and a topic share one set of names.")
        {
            RecoverySteps = ["Declare each namespace, queue, topic and subscription once, under a name nothing beside it has."],
        };

    internal static int RequirePositive(int value)
        => value >= 1 ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "The delivery count has to be at least 1.");
}

internal sealed class ServiceBusTopologySource
{
    private ServiceBusTopologySource(string? configPath, ServiceBusEmulatorTopologyDefinition? topology, string origin)
    {
        ConfigPath = configPath;
        Topology = topology;
        Origin = origin;
    }

    public string? ConfigPath { get; }

    public ServiceBusEmulatorTopologyDefinition? Topology { get; }

    /// <summary>
    /// Which definitions this source was declared by, for a refusal to name them.
    /// </summary>
    public string Origin { get; }

    public bool IsPath => ConfigPath is not null;

    public static ServiceBusTopologySource FromPath(string configPath, string origin)
    {
        if (string.IsNullOrWhiteSpace(configPath))
            throw new ArgumentException("Topology config path must not be empty.", nameof(configPath));

        return new ServiceBusTopologySource(configPath, null, origin);
    }

    public static ServiceBusTopologySource FromTopology(ServiceBusEmulatorTopologyDefinition topology, string origin)
    {
        ArgumentNullException.ThrowIfNull(topology);
        return new ServiceBusTopologySource(null, topology, origin);
    }

    public bool SemanticallyEquals(ServiceBusTopologySource other)
    {
        ArgumentNullException.ThrowIfNull(other);

        if (IsPath && other.IsPath)
            return string.Equals(ConfigPath, other.ConfigPath, StringComparison.OrdinalIgnoreCase);

        // Compared as declared, not as the emulator reads it: a topology that leaves logging unset and one that asks
        // for the console write the same file, but only the second disagrees with a third that asks for a file.
        if (!IsPath && !other.IsPath)
            return string.Equals(JsonConvert.SerializeObject(Topology), JsonConvert.SerializeObject(other.Topology), StringComparison.Ordinal);

        return false;
    }

    /// <summary>
    /// One topology holding what both sources declare.
    /// </summary>
    /// <remarks>
    /// Fluent topologies from several definitions are united: each declares the entities it uses, and an entity two
    /// of them declare has to be declared alike. A config file is taken as it is and cannot be united with anything,
    /// because the framework does not read it.
    /// </remarks>
    /// <exception cref="FrameworkConfigurationException">The sources cannot be united.</exception>
    public ServiceBusTopologySource MergeWith(ServiceBusTopologySource other)
    {
        ArgumentNullException.ThrowIfNull(other);

        if (SemanticallyEquals(other))
            return this;

        if (IsPath || other.IsPath)
            throw new FrameworkConfigurationException($"Two Service Bus topology sources were configured, {Describe()} and {other.Describe()}, and a topology config file cannot be combined with another source.")
            {
                RecoverySteps =
                [
                    "Describe every definition's entities with ConfigureServiceBusTopology; fluent topologies are combined.",
                    "Or keep the config file as the only source, naming every entity the run uses.",
                ],
            };

        return FromTopology(ServiceBusTopologyMerge.Merge(Topology!, Origin, other.Topology!, other.Origin), $"{Origin}, {other.Origin}");
    }

    public string Describe()
    {
        return IsPath
            ? $"path '{ConfigPath}' from {Origin}"
            : $"a fluent Service Bus topology from {Origin}";
    }
}

/// <summary>
/// Unites two fluent topologies, entity by entity.
/// </summary>
internal static class ServiceBusTopologyMerge
{
    internal static ServiceBusEmulatorTopologyDefinition Merge(ServiceBusEmulatorTopologyDefinition left, string leftOrigin, ServiceBusEmulatorTopologyDefinition right, string rightOrigin)
    {
        string Conflict(string what) => $"{what} is declared differently by {leftOrigin} and by {rightOrigin}.";

        // Only two settings can disagree; a topology that says nothing about logging leaves it to the other.
        if (left.UserConfig.Logging is { } leftLogging && right.UserConfig.Logging is { } rightLogging && leftLogging != rightLogging)
            throw Refusal(Conflict("The emulator's logging"));

        List<ServiceBusEmulatorNamespaceDefinition> namespaces = [.. left.UserConfig.Namespaces];
        foreach (ServiceBusEmulatorNamespaceDefinition incoming in right.UserConfig.Namespaces)
        {
            int index = namespaces.FindIndex(existing => TopologyNames.Same(existing.Name, incoming.Name));
            if (index < 0)
            {
                namespaces.Add(incoming);
                continue;
            }

            ServiceBusEmulatorNamespaceDefinition existing = namespaces[index];
            if (!string.Equals(existing.Name, incoming.Name, StringComparison.Ordinal))
                throw Refusal(Conflict($"Namespace '{incoming.Name}'"));

            RefuseQueueTopicCollisions(existing, incoming, Conflict);
            namespaces[index] = existing with
            {
                Queues = Unite(existing.Queues, incoming.Queues, queue => queue.Name, (a, _) => throw Refusal(Conflict($"Queue '{incoming.Name}/{a.Name}'"))),
                Topics = Unite(existing.Topics, incoming.Topics, topic => topic.Name, (a, b) => MergeTopic(incoming.Name, a, b, Conflict)),
            };
        }

        return new ServiceBusEmulatorTopologyDefinition(left.UserConfig with { Namespaces = namespaces, Logging = left.UserConfig.Logging ?? right.UserConfig.Logging });
    }

    /// <summary>
    /// Refuses a name one side declares as a queue and the other as a topic: the two share one set of names.
    /// </summary>
    private static void RefuseQueueTopicCollisions(ServiceBusEmulatorNamespaceDefinition left, ServiceBusEmulatorNamespaceDefinition right, Func<string, string> conflict)
    {
        foreach ((IReadOnlyList<ServiceBusEmulatorQueueDefinition> queues, IReadOnlyList<ServiceBusEmulatorTopicDefinition> topics) in new[] { (left.Queues, right.Topics), (right.Queues, left.Topics) })
        {
            foreach (ServiceBusEmulatorQueueDefinition queue in queues)
            {
                if (TopologyNames.EntityNamed(queue.Name, [], topics) is not null)
                    throw Refusal(conflict($"'{left.Name}/{queue.Name}', a queue to one and a topic to the other,"));
            }
        }
    }

    private static ServiceBusEmulatorTopicDefinition MergeTopic(string namespaceName, ServiceBusEmulatorTopicDefinition left, ServiceBusEmulatorTopicDefinition right, Func<string, string> conflict)
    {
        if (!string.Equals(left.Name, right.Name, StringComparison.Ordinal) || !SameJson(left.Properties, right.Properties))
            throw Refusal(conflict($"Topic '{namespaceName}/{left.Name}'"));

        return left with
        {
            Subscriptions = Unite(left.Subscriptions, right.Subscriptions, subscription => subscription.Name, (a, _) => throw Refusal(conflict($"Subscription '{namespaceName}/{left.Name}/{a.Name}'"))),
        };
    }

    /// <summary>
    /// Every item of both lists by name; an item both declare alike is kept once, and one they declare differently is
    /// handed to <paramref name="differ"/>.
    /// </summary>
    private static IReadOnlyList<T> Unite<T>(IReadOnlyList<T> left, IReadOnlyList<T> right, Func<T, string> nameOf, Func<T, T, T> differ)
    {
        List<T> united = [.. left];
        foreach (T incoming in right)
        {
            // Names that differ only in case are one name to the emulator, and two spellings of it are not one
            // declaration, so they land on the same entry and differ.
            int index = united.FindIndex(existing => TopologyNames.Same(nameOf(existing), nameOf(incoming)));
            if (index < 0)
                united.Add(incoming);
            else if (!SameJson(united[index], incoming))
                united[index] = differ(united[index], incoming);
        }

        return united;
    }

    private static bool SameJson(object? left, object? right)
        => string.Equals(JsonConvert.SerializeObject(left), JsonConvert.SerializeObject(right), StringComparison.Ordinal);

    private static FrameworkConfigurationException Refusal(string message)
        => new(message)
        {
            RecoverySteps = ["Declare a shared entity the same way everywhere, or declare it in one definition only, such as a DockerAzureInfrastructureDefinition."],
        };
}

internal sealed record MaterializedServiceBusTopology(string ConfigPath, bool IsTemporary)
{
    /// <summary>
    /// Removes a file written for this run when the emulator never came up to own it.
    /// </summary>
    internal void DiscardIfTemporary()
    {
        if (IsTemporary && File.Exists(ConfigPath))
            File.Delete(ConfigPath);
    }
}

internal static class ServiceBusTopologyMaterializer
{
    internal static MaterializedServiceBusTopology Materialize(ServiceBusTopologySource source, ScopedLogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(source);

        if (source.ConfigPath is not null)
            return new MaterializedServiceBusTopology(ServiceBusConfigLocator.Resolve(source.ConfigPath, logger), false);

        string topologyDirectory = ContainerLeftovers.TopologyDirectory;
        Directory.CreateDirectory(topologyDirectory);

        string topologyPath = Path.Combine(topologyDirectory, $"{Guid.NewGuid():N}.json");
        File.WriteAllText(topologyPath, ServiceBusTopologySerializer.Serialize(source.Topology!));
        return new MaterializedServiceBusTopology(topologyPath, true);
    }
}

internal sealed class ServiceBusRuntimeState(ServiceBusContainer container, string? temporaryConfigPath) : IAsyncDisposable
{
    public ServiceBusContainer Container { get; } = container;

    public async ValueTask DisposeAsync()
    {
        // The CLI route first, like every other container teardown in the family: disposing through
        // the client can leave a container behind when the daemon is busy. On its own token, because
        // disposal has none; the CLI runner applies its own ceiling.
        await ContainerDockerCommands.ForceRemoveContainerAsync(Container, CancellationToken.None).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(temporaryConfigPath) && File.Exists(temporaryConfigPath))
            File.Delete(temporaryConfigPath);
    }
}

internal static class ServiceBusTopologySerializer
{
    internal static string Serialize(ServiceBusEmulatorTopologyDefinition topology)
    {
        ArgumentNullException.ThrowIfNull(topology);

        // Written out even when no definition set it: the console is the emulator's own default, and the file then
        // says what the emulator does instead of leaving a reader to know it.
        ServiceBusEmulatorTopologyDefinition written = topology.UserConfig.Logging is null
            ? topology with { UserConfig = topology.UserConfig with { Logging = new ServiceBusEmulatorLoggingDefinition(nameof(ServiceBusEmulatorLogging.Console)) } }
            : topology;

        // Indented because the emulator's config is something a person reads when a run misbehaves, and
        // the property names are spelled out on the records rather than left to a naming policy: they are
        // the emulator's contract, not this package's preference.
        return JsonConvert.SerializeObject(written, Formatting.Indented);
    }
}

internal sealed record ServiceBusEmulatorTopologyDefinition(
    [property: JsonProperty("UserConfig")] ServiceBusEmulatorUserConfigDefinition UserConfig);

internal sealed record ServiceBusEmulatorUserConfigDefinition(
    [property: JsonProperty("Namespaces")] IReadOnlyList<ServiceBusEmulatorNamespaceDefinition> Namespaces,
    [property: JsonProperty("Logging")] ServiceBusEmulatorLoggingDefinition? Logging);

internal sealed record ServiceBusEmulatorNamespaceDefinition(
    [property: JsonProperty("Name")] string Name,
    [property: JsonProperty("Queues")] IReadOnlyList<ServiceBusEmulatorQueueDefinition> Queues,
    [property: JsonProperty("Topics")] IReadOnlyList<ServiceBusEmulatorTopicDefinition> Topics);

internal sealed record ServiceBusEmulatorQueueDefinition(
    [property: JsonProperty("Name")] string Name,
    [property: JsonProperty("Properties", NullValueHandling = NullValueHandling.Ignore)] ServiceBusEmulatorQueueProperties? Properties);

internal sealed record ServiceBusEmulatorTopicDefinition(
    [property: JsonProperty("Name")] string Name,
    [property: JsonProperty("Properties", NullValueHandling = NullValueHandling.Ignore)] ServiceBusEmulatorTopicProperties? Properties,
    [property: JsonProperty("Subscriptions")] IReadOnlyList<ServiceBusEmulatorSubscriptionDefinition> Subscriptions);

internal sealed record ServiceBusEmulatorSubscriptionDefinition(
    [property: JsonProperty("Name")] string Name,
    [property: JsonProperty("Properties", NullValueHandling = NullValueHandling.Ignore)] ServiceBusEmulatorSubscriptionProperties? Properties,
    [property: JsonProperty("Rules", NullValueHandling = NullValueHandling.Ignore)] IReadOnlyList<ServiceBusEmulatorRuleDefinition>? Rules);

/// <remarks>
/// Durations are written as ISO-8601 (<c>PT1M</c>), the format the emulator's config uses. Unset values are left out,
/// so the emulator applies its own default rather than one this package would have to keep in step with it.
/// </remarks>
[JsonObject(ItemNullValueHandling = NullValueHandling.Ignore)]
internal sealed record ServiceBusEmulatorQueueProperties(
    bool? DeadLetteringOnMessageExpiration = null,
    [property: JsonConverter(typeof(IsoDurationConverter))] TimeSpan? DefaultMessageTimeToLive = null,
    [property: JsonConverter(typeof(IsoDurationConverter))] TimeSpan? DuplicateDetectionHistoryTimeWindow = null,
    string? ForwardDeadLetteredMessagesTo = null,
    string? ForwardTo = null,
    [property: JsonConverter(typeof(IsoDurationConverter))] TimeSpan? LockDuration = null,
    int? MaxDeliveryCount = null,
    bool? RequiresDuplicateDetection = null,
    bool? RequiresSession = null)
{
    internal ServiceBusEmulatorQueueProperties? OrNullWhenUnset() => this == new ServiceBusEmulatorQueueProperties() ? null : this;
}

[JsonObject(ItemNullValueHandling = NullValueHandling.Ignore)]
internal sealed record ServiceBusEmulatorTopicProperties(
    [property: JsonConverter(typeof(IsoDurationConverter))] TimeSpan? DefaultMessageTimeToLive = null,
    [property: JsonConverter(typeof(IsoDurationConverter))] TimeSpan? DuplicateDetectionHistoryTimeWindow = null,
    bool? RequiresDuplicateDetection = null)
{
    internal ServiceBusEmulatorTopicProperties? OrNullWhenUnset() => this == new ServiceBusEmulatorTopicProperties() ? null : this;
}

[JsonObject(ItemNullValueHandling = NullValueHandling.Ignore)]
internal sealed record ServiceBusEmulatorSubscriptionProperties(
    bool? DeadLetteringOnMessageExpiration = null,
    [property: JsonConverter(typeof(IsoDurationConverter))] TimeSpan? DefaultMessageTimeToLive = null,
    [property: JsonConverter(typeof(IsoDurationConverter))] TimeSpan? LockDuration = null,
    int? MaxDeliveryCount = null,
    string? ForwardDeadLetteredMessagesTo = null,
    string? ForwardTo = null,
    bool? RequiresSession = null)
{
    internal ServiceBusEmulatorSubscriptionProperties? OrNullWhenUnset() => this == new ServiceBusEmulatorSubscriptionProperties() ? null : this;
}

internal sealed record ServiceBusEmulatorRuleDefinition(
    [property: JsonProperty("Name")] string Name,
    [property: JsonProperty("Properties")] ServiceBusEmulatorRuleProperties Properties);

[JsonObject(ItemNullValueHandling = NullValueHandling.Ignore)]
internal sealed record ServiceBusEmulatorRuleProperties(
    string FilterType,
    ServiceBusEmulatorSqlFilterDefinition? SqlFilter,
    ServiceBusEmulatorCorrelationFilterDefinition? CorrelationFilter,
    ServiceBusEmulatorActionDefinition? Action);

internal sealed record ServiceBusEmulatorSqlFilterDefinition(string SqlExpression);

internal sealed record ServiceBusEmulatorActionDefinition(string SqlExpression);

/// <remarks>
/// Compared by the serialized form wherever equality matters: <see cref="Properties"/> is a dictionary, which a record
/// compares by reference.
/// </remarks>
[JsonObject(ItemNullValueHandling = NullValueHandling.Ignore)]
internal sealed record ServiceBusEmulatorCorrelationFilterDefinition(
    string? ContentType = null,
    string? CorrelationId = null,
    string? Label = null,
    string? MessageId = null,
    string? ReplyTo = null,
    string? ReplyToSessionId = null,
    string? SessionId = null,
    string? To = null,
    IReadOnlyDictionary<string, string>? Properties = null);

internal sealed record ServiceBusEmulatorLoggingDefinition(
    [property: JsonProperty("Type")] string Type);

/// <summary>
/// Writes a duration the way the emulator's config spells it: ISO-8601, <c>PT1H</c>.
/// </summary>
internal sealed class IsoDurationConverter : JsonConverter<TimeSpan?>
{
    public override void WriteJson(JsonWriter writer, TimeSpan? value, JsonSerializer serializer)
    {
        if (value is { } duration)
            writer.WriteValue(System.Xml.XmlConvert.ToString(duration));
        else
            writer.WriteNull();
    }

    public override TimeSpan? ReadJson(JsonReader reader, Type objectType, TimeSpan? existingValue, bool hasExistingValue, JsonSerializer serializer)
        => reader.Value is string text ? System.Xml.XmlConvert.ToTimeSpan(text) : null;
}
