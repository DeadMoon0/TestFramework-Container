using System;
using System.Collections.Generic;
using System.Linq;
using TestFramework.Container.Azure;
using TestFramework.Core.Exceptions;
using Xunit;

namespace TestFramework.Container.Azure.Tests;

/// <summary>
/// The exact file the Service Bus emulator reads.
/// </summary>
/// <remarks>
/// <para>
/// The emulator loads this at startup and fails to host anything if a name is spelled differently, so the
/// text matters rather than the shape. Nothing pinned it before: the only check was a smoke test that needs
/// a Docker daemon, which means the file's contents were unverified anywhere a daemon was missing - and
/// that is exactly where a JSON library swap would go unnoticed.
/// </para>
/// <para>
/// So this pins the output verbatim. It was written against the System.Text.Json implementation and kept
/// passing across the move to Newtonsoft, which is what makes that move a verified one instead of a hope. The
/// property names, the <c>Properties</c> nesting and the ISO-8601 durations follow the emulator's documented
/// config, which is the contract here.
/// </para>
/// </remarks>
public class ServiceBusTopologySerializerTests
{
    [Fact]
    public void Serialize_WritesTheEmulatorsOwnShapeAndNames()
    {
        ServiceBusEmulatorTopologyDefinition topology = new(
            new ServiceBusEmulatorUserConfigDefinition(
                [
                    new ServiceBusEmulatorNamespaceDefinition(
                        "sbemulatorns",
                        [new ServiceBusEmulatorQueueDefinition("orders", null)],
                        [
                            new ServiceBusEmulatorTopicDefinition(
                                "events",
                                null,
                                [new ServiceBusEmulatorSubscriptionDefinition("audit", null, null)]),
                        ]),
                ],
                new ServiceBusEmulatorLoggingDefinition("File")));

        string json = ServiceBusTopologySerializer.Serialize(topology);

        // Both sides normalised: the emulator does not care which line ending it reads, and this file's
        // own endings should not decide whether the test passes.
        string expected = """
            {
              "UserConfig": {
                "Namespaces": [
                  {
                    "Name": "sbemulatorns",
                    "Queues": [
                      {
                        "Name": "orders"
                      }
                    ],
                    "Topics": [
                      {
                        "Name": "events",
                        "Subscriptions": [
                          {
                            "Name": "audit"
                          }
                        ]
                      }
                    ]
                  }
                ],
                "Logging": {
                  "Type": "File"
                }
              }
            }
            """;

        AssertSameJson(expected, json);
    }

    [Fact]
    public void TheFluentTopology_WritesEverySettingTheEmulatorDocuments()
    {
        DockerServiceBusTopologyBuilder builder = new DockerServiceBusTopologyBuilder()
            .Logging(ServiceBusEmulatorLogging.File)
            .AddNamespace("sbemulatorns", ns => ns
                .AddQueue("orders", queue => queue
                    .DeadLetteringOnMessageExpiration(true)
                    .DefaultMessageTimeToLive(TimeSpan.FromHours(1))
                    .DuplicateDetectionHistoryTimeWindow(TimeSpan.FromSeconds(20))
                    .ForwardDeadLetteredMessagesTo("orders-dlq")
                    .ForwardTo("orders-out")
                    .LockDuration(TimeSpan.FromMinutes(1))
                    .MaxDeliveryCount(3)
                    .RequiresDuplicateDetection(true)
                    .RequiresSession(true))
                .AddTopic("events", topic => topic
                    .DefaultMessageTimeToLive(TimeSpan.FromHours(1))
                    .DuplicateDetectionHistoryTimeWindow(TimeSpan.FromSeconds(20))
                    .RequiresDuplicateDetection(false)
                    .AddSubscription("mail", subscription => subscription
                        .DeadLetteringOnMessageExpiration(false)
                        .DefaultMessageTimeToLive(TimeSpan.FromMinutes(30))
                        .LockDuration(TimeSpan.FromSeconds(45))
                        .MaxDeliveryCount(5)
                        .ForwardDeadLetteredMessagesTo("mail-dlq")
                        .ForwardTo("mail-out")
                        .RequiresSession(false)
                        .SqlFilter("mail-only", "channel = 'mail'", "SET sys.To = 'mail'"))
                    .AddSubscription("correlated", subscription => subscription
                        .CorrelationFilter("by-everything", filter => filter
                            .ContentType("application/json")
                            .CorrelationId("c1")
                            .Label("subject")
                            .MessageId("m1")
                            .ReplyTo("replies")
                            .ReplyToSessionId("rs1")
                            .SessionId("s1")
                            .To("target")
                            .Property("tenant", "a")))));

        string json = ServiceBusTopologySerializer.Serialize(builder.Build());

        string expected = """
            {
              "UserConfig": {
                "Namespaces": [
                  {
                    "Name": "sbemulatorns",
                    "Queues": [
                      {
                        "Name": "orders",
                        "Properties": {
                          "DeadLetteringOnMessageExpiration": true,
                          "DefaultMessageTimeToLive": "PT1H",
                          "DuplicateDetectionHistoryTimeWindow": "PT20S",
                          "ForwardDeadLetteredMessagesTo": "orders-dlq",
                          "ForwardTo": "orders-out",
                          "LockDuration": "PT1M",
                          "MaxDeliveryCount": 3,
                          "RequiresDuplicateDetection": true,
                          "RequiresSession": true
                        }
                      }
                    ],
                    "Topics": [
                      {
                        "Name": "events",
                        "Properties": {
                          "DefaultMessageTimeToLive": "PT1H",
                          "DuplicateDetectionHistoryTimeWindow": "PT20S",
                          "RequiresDuplicateDetection": false
                        },
                        "Subscriptions": [
                          {
                            "Name": "mail",
                            "Properties": {
                              "DeadLetteringOnMessageExpiration": false,
                              "DefaultMessageTimeToLive": "PT30M",
                              "LockDuration": "PT45S",
                              "MaxDeliveryCount": 5,
                              "ForwardDeadLetteredMessagesTo": "mail-dlq",
                              "ForwardTo": "mail-out",
                              "RequiresSession": false
                            },
                            "Rules": [
                              {
                                "Name": "mail-only",
                                "Properties": {
                                  "FilterType": "Sql",
                                  "SqlFilter": {
                                    "SqlExpression": "channel = 'mail'"
                                  },
                                  "Action": {
                                    "SqlExpression": "SET sys.To = 'mail'"
                                  }
                                }
                              }
                            ]
                          },
                          {
                            "Name": "correlated",
                            "Rules": [
                              {
                                "Name": "by-everything",
                                "Properties": {
                                  "FilterType": "Correlation",
                                  "CorrelationFilter": {
                                    "ContentType": "application/json",
                                    "CorrelationId": "c1",
                                    "Label": "subject",
                                    "MessageId": "m1",
                                    "ReplyTo": "replies",
                                    "ReplyToSessionId": "rs1",
                                    "SessionId": "s1",
                                    "To": "target",
                                    "Properties": {
                                      "tenant": "a"
                                    }
                                  }
                                }
                              }
                            ]
                          }
                        ]
                      }
                    ]
                  }
                ],
                "Logging": {
                  "Type": "File"
                }
              }
            }
            """;

        AssertSameJson(expected, json);
    }

    [Fact]
    public void ASettingLeftUnset_IsNotWritten_SoTheEmulatorKeepsItsDefault()
    {
        DockerServiceBusTopologyBuilder builder = new DockerServiceBusTopologyBuilder()
            .AddNamespace("sbemulatorns", ns => ns.AddQueue("orders", queue => queue.MaxDeliveryCount(3)));

        string json = ServiceBusTopologySerializer.Serialize(builder.Build());

        Assert.Contains("\"MaxDeliveryCount\": 3", json, StringComparison.Ordinal);
        Assert.DoesNotContain("LockDuration", json, StringComparison.Ordinal);
        Assert.DoesNotContain("ForwardTo", json, StringComparison.Ordinal);
    }

    [Fact]
    public void ACorrelationFilterThatMatchesNothingInParticular_IsRefused()
    {
        Assert.Throws<FrameworkConfigurationException>(() => new DockerServiceBusTopologyBuilder()
            .AddNamespace("ns", ns => ns.AddTopic("t", topic => topic.AddSubscription("s", subscription => subscription.CorrelationFilter("any", _ => { })))));
    }

    [Fact]
    public void TwoRulesOfOneNameOnOneSubscription_AreRefused()
    {
        Assert.Throws<FrameworkConfigurationException>(() => new DockerServiceBusTopologyBuilder()
            .AddNamespace("ns", ns => ns.AddTopic("t", topic => topic.AddSubscription("s", subscription => subscription
                .SqlFilter("r", "a = 1")
                .SqlFilter("r", "b = 1")))));
    }

    [Fact]
    public void ADeliveryCountBelowOne_IsRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new DockerServiceBusTopologyBuilder()
            .AddNamespace("ns", ns => ns.AddQueue("q", queue => queue.MaxDeliveryCount(0))));
    }

    [Fact]
    public void TwoDisjointTopologies_AreUnited()
    {
        ServiceBusTopologySource orders = Fluent("Orders", ns => ns.AddQueue("orders"));
        ServiceBusTopologySource events = Fluent("Events", ns => ns.AddTopic("events", topic => topic.AddSubscription("audit")));

        ServiceBusTopologySource united = orders.MergeWith(events);

        string json = ServiceBusTopologySerializer.Serialize(united.Topology!);
        Assert.Contains("\"orders\"", json, StringComparison.Ordinal);
        Assert.Contains("\"audit\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void TwoSubscriptionsOfOneTopic_FromTwoDefinitions_AreUnitedUnderTheTopic()
    {
        ServiceBusTopologySource mail = Fluent("Mail", ns => ns.AddTopic("out", topic => topic.AddSubscription("mail", s => s.SqlFilter("m", "channel = 'mail'"))));
        ServiceBusTopologySource sftp = Fluent("Sftp", ns => ns.AddTopic("out", topic => topic.AddSubscription("sftp", s => s.SqlFilter("s", "channel = 'sftp'"))));

        ServiceBusEmulatorTopicDefinition topic = Assert.Single(Assert.Single(mail.MergeWith(sftp).Topology!.UserConfig.Namespaces).Topics);

        Assert.Equal(["mail", "sftp"], [.. topic.Subscriptions.Select(subscription => subscription.Name)]);
    }

    [Fact]
    public void AnEntityTwoDefinitionsDeclareAlike_IsKeptOnce()
    {
        ServiceBusTopologySource first = Fluent("First", ns => ns.AddQueue("orders", queue => queue.MaxDeliveryCount(3)));
        ServiceBusTopologySource second = Fluent("Second", ns => ns.AddQueue("orders", queue => queue.MaxDeliveryCount(3)).AddQueue("other"));

        ServiceBusEmulatorNamespaceDefinition ns = Assert.Single(first.MergeWith(second).Topology!.UserConfig.Namespaces);

        Assert.Equal(["orders", "other"], [.. ns.Queues.Select(queue => queue.Name)]);
    }

    [Fact]
    public void AnEntityTwoDefinitionsDeclareDifferently_IsRefused_NamingBoth()
    {
        ServiceBusTopologySource first = Fluent("First", ns => ns.AddQueue("orders", queue => queue.MaxDeliveryCount(3)));
        ServiceBusTopologySource second = Fluent("Second", ns => ns.AddQueue("orders", queue => queue.MaxDeliveryCount(5)));

        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() => first.MergeWith(second));

        Assert.Contains("First", refusal.FriendlyMessage, StringComparison.Ordinal);
        Assert.Contains("Second", refusal.FriendlyMessage, StringComparison.Ordinal);
        Assert.Contains("orders", refusal.FriendlyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void AConfigFile_CannotBeUnitedWithAFluentTopology()
    {
        ServiceBusTopologySource file = ServiceBusTopologySource.FromPath("config.json", "FileDefinition");
        ServiceBusTopologySource fluent = Fluent("Fluent", ns => ns.AddQueue("orders"));

        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() => file.MergeWith(fluent));

        Assert.Contains("FileDefinition", refusal.FriendlyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void ATopologyThatSaysNothingAboutLogging_IsUnitedWithOneThatWritesToAFile()
    {
        ServiceBusTopologySource orders = Fluent("Orders", ns => ns.AddQueue("orders"));
        ServiceBusTopologySource events = ServiceBusTopologySource.FromTopology(new DockerServiceBusTopologyBuilder()
            .AddNamespace("sbemulatorns", ns => ns.AddTopic("events"))
            .Logging(ServiceBusEmulatorLogging.File)
            .Build(), "Events");

        string json = ServiceBusTopologySerializer.Serialize(orders.MergeWith(events).Topology!);

        Assert.Contains("\"Type\": \"File\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void ATopologyThatSaysNothingAboutLogging_LogsToTheConsole_AsTheEmulatorDoesByDefault()
    {
        string json = ServiceBusTopologySerializer.Serialize(new DockerServiceBusTopologyBuilder().AddNamespace("sbemulatorns", ns => ns.AddQueue("orders")).Build());

        Assert.Contains("\"Type\": \"Console\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void TwoTopologiesThatAskForDifferentLogging_AreRefused()
    {
        ServiceBusTopologySource console = ServiceBusTopologySource.FromTopology(new DockerServiceBusTopologyBuilder()
            .AddNamespace("sbemulatorns", ns => ns.AddQueue("orders")).Logging(ServiceBusEmulatorLogging.Console).Build(), "Console");
        ServiceBusTopologySource file = ServiceBusTopologySource.FromTopology(new DockerServiceBusTopologyBuilder()
            .AddNamespace("sbemulatorns", ns => ns.AddQueue("events")).Logging(ServiceBusEmulatorLogging.File).Build(), "File");

        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() => console.MergeWith(file));

        Assert.Contains("logging", refusal.FriendlyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void AQueueDeclaredTwiceInOneNamespace_IsRefused()
    {
        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() => new DockerServiceBusTopologyBuilder()
            .AddNamespace("sbemulatorns", ns => ns.AddQueue("orders").AddQueue("orders")));

        Assert.Contains("'orders'", refusal.FriendlyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void ATopicDeclaredTwiceInOneNamespace_IsRefused()
    {
        Assert.Throws<FrameworkConfigurationException>(() => new DockerServiceBusTopologyBuilder()
            .AddNamespace("sbemulatorns", ns => ns.AddTopic("events").AddTopic("events", topic => topic.AddSubscription("audit"))));
    }

    [Fact]
    public void ASubscriptionDeclaredTwiceOnOneTopic_IsRefused()
    {
        Assert.Throws<FrameworkConfigurationException>(() => new DockerServiceBusTopologyBuilder()
            .AddNamespace("sbemulatorns", ns => ns.AddTopic("events", topic => topic.AddSubscription("audit").AddSubscription("audit"))));
    }

    [Fact]
    public void ANamespaceDeclaredTwiceInOneTopology_IsRefused()
    {
        Assert.Throws<FrameworkConfigurationException>(() => new DockerServiceBusTopologyBuilder()
            .AddNamespace("sbemulatorns", ns => ns.AddQueue("orders"))
            .AddNamespace("sbemulatorns", ns => ns.AddQueue("events")));
    }

    [Fact]
    public void AQueueAndATopicOfOneName_AreRefused()
    {
        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() => new DockerServiceBusTopologyBuilder()
            .AddNamespace("sbemulatorns", ns => ns.AddQueue("orders").AddTopic("orders")));

        Assert.Contains("'orders'", refusal.FriendlyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void EntityNamesThatDifferOnlyInCase_AreOneName()
    {
        Assert.Throws<FrameworkConfigurationException>(() => new DockerServiceBusTopologyBuilder()
            .AddNamespace("sbemulatorns", ns => ns.AddQueue("orders").AddQueue("Orders")));
    }

    [Fact]
    public void AQueueOfOneDefinition_AndATopicOfAnother_WithOneName_AreRefused_NamingBoth()
    {
        ServiceBusTopologySource queue = Fluent("QueueDefinition", ns => ns.AddQueue("orders"));
        ServiceBusTopologySource topic = Fluent("TopicDefinition", ns => ns.AddTopic("orders"));

        FrameworkConfigurationException refusal = Assert.Throws<FrameworkConfigurationException>(() => queue.MergeWith(topic));

        Assert.Contains("QueueDefinition", refusal.FriendlyMessage, StringComparison.Ordinal);
        Assert.Contains("TopicDefinition", refusal.FriendlyMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void TwoDefinitionsSpellingOneEntityInDifferentCase_AreRefused()
    {
        ServiceBusTopologySource first = Fluent("First", ns => ns.AddQueue("orders"));
        ServiceBusTopologySource second = Fluent("Second", ns => ns.AddQueue("Orders"));

        Assert.Throws<FrameworkConfigurationException>(() => first.MergeWith(second));
    }

    private static ServiceBusTopologySource Fluent(string origin, Action<DockerServiceBusNamespaceBuilder> configure)
        => ServiceBusTopologySource.FromTopology(new DockerServiceBusTopologyBuilder().AddNamespace("sbemulatorns", configure).Build(), origin);

    private static void AssertSameJson(string expected, string actual)
        => Assert.Equal(expected.ReplaceLineEndings("\n").TrimEnd(), actual.ReplaceLineEndings("\n").TrimEnd());
}
