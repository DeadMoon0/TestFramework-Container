using System;
using System.Collections.Generic;
using System.Linq;
using TestFramework.Azure;
using TestFramework.Azure.Identifier;
using TestFramework.Core.Environment;
using TestFramework.Core.Environment.Graph;
using TestFramework.Core.Exceptions;
using Xunit;
using static TestFramework.Container.Azure.Tests.AppConfigFunctionAppTests;

namespace TestFramework.Container.Azure.Tests;

/// <summary>
/// One definition declares several Service Bus identifiers, one entity each, and every one of them is served as if it
/// had a definition of its own.
/// </summary>
public class DockerServiceBusEntitiesDefinitionTests
{
    [Fact]
    public void Each_declared_entity_is_served_as_an_identifier_naming_its_entity()
    {
        DockerAzureEnvironment environment = OrdersEnvironment();

        Dictionary<string, IReadOnlyDictionary<ValueKey, string>> declared = environment.Nodes
            .Where(node => node.KindName == AzureResourceKinds.ServiceBus)
            .ToDictionary(node => node.Identifier, node => node.DeclaredValues);

        Assert.Equal("orders-out", declared["orders-out-bus"][new ValueKey(AzureResourceKinds.TopicNameValue)]);
        Assert.False(declared["orders-out-bus"].ContainsKey(new ValueKey(AzureResourceKinds.SubscriptionNameValue)));
        Assert.Equal("orders-out", declared["billing-in-bus"][new ValueKey(AzureResourceKinds.TopicNameValue)]);
        Assert.Equal("billing", declared["billing-in-bus"][new ValueKey(AzureResourceKinds.SubscriptionNameValue)]);
        Assert.Equal("orders-errors", declared["orders-errors-bus"][new ValueKey(AzureResourceKinds.QueueNameValue)]);
    }

    [Fact]
    public void A_run_that_uses_one_entity_starts_the_emulator_for_it()
    {
        DockerAzureEnvironment environment = OrdersEnvironment();

        IReadOnlyCollection<EnvComponentIdentifier> components = environment.ResolveComponents([], [new EnvironmentRequirement(AzureResourceKinds.ServiceBus, "billing-in-bus")]);

        Assert.Contains(DockerAzureEnvironment.ServiceBusComponentId, components);
        Assert.Equal(["billing-in-bus"], environment.UsedServiceBusIdentifiers);
    }

    [Fact]
    public void An_entity_the_topology_does_not_create_is_refused_when_the_run_is_planned()
    {
        DockerAzureEnvironment environment = new DockerAzureEnvironment().Include<MisspeltEntities>();

        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() =>
            environment.ResolveComponents([], [new EnvironmentRequirement(AzureResourceKinds.ServiceBus, "orders-out-bus")]));

        Assert.Contains("'shipping'", refusal.FriendlyMessage, StringComparison.Ordinal);
        Assert.Contains("'shipping-in-bus'", refusal.FriendlyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void An_identifier_declared_twice_in_one_definition_is_refused()
    {
        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() =>
            new DockerAzureEnvironment().Include<TwiceDeclaredEntities>());

        Assert.Contains("'orders-out-bus'", refusal.FriendlyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void An_identifier_an_entity_and_a_Service_Bus_definition_both_declare_is_refused_in_either_order()
    {
        FrameworkConfigurationException entitiesFirst = Assert.Throws<FrameworkConfigurationException>(() =>
            OrdersEnvironment().Include<OrdersOutBusDefinition>());
        FrameworkConfigurationException definitionFirst = Assert.Throws<FrameworkConfigurationException>(() =>
            new DockerAzureEnvironment().Include<OrdersOutBusDefinition>().Include<OrdersBusEntities>());

        Assert.Contains(nameof(OrdersOutBusDefinition), entitiesFirst.FriendlyMessage, StringComparison.Ordinal);
        Assert.Contains(nameof(OrdersBusEntities), entitiesFirst.FriendlyMessage, StringComparison.Ordinal);
        Assert.Contains(nameof(OrdersOutBusDefinition), definitionFirst.FriendlyMessage, StringComparison.Ordinal);
        Assert.Contains(nameof(OrdersBusEntities), definitionFirst.FriendlyMessage, StringComparison.Ordinal);
    }

    private sealed class MisspeltEntities : DockerServiceBusEntitiesDefinition
    {
        protected override void ConfigureEntities(DockerServiceBusEntitiesBuilder entities) => entities
            .Topic("orders-out-bus", "orders-out")
            .Subscription("shipping-in-bus", "orders-out", "shipping");

        protected override void ConfigureServiceBusTopology(DockerServiceBusTopologyBuilder builder)
            => builder.AddNamespace("sbemulatorns", ns => ns.AddTopic("orders-out", topic => topic.AddSubscription("billing")));
    }

    private sealed class TwiceDeclaredEntities : DockerServiceBusEntitiesDefinition
    {
        protected override void ConfigureEntities(DockerServiceBusEntitiesBuilder entities) => entities
            .Topic("orders-out-bus", "orders-out")
            .Queue("orders-out-bus", "orders-errors");
    }

    private sealed class OrdersOutBusDefinition : DockerServiceBusDefinition
    {
        public override ServiceBusIdentifier Identifier => "orders-out-bus";
    }
}
