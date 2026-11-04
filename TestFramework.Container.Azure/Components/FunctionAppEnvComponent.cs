using TestFramework.Config;
using TestFramework.Core.Steps;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using TestFramework.Azure.Configuration;
using TestFramework.Azure.Configuration.SpecificConfigs;
using TestFramework.Container.Sources;
using TestFramework.Core.Artifacts;
using TestFramework.Core.Exceptions;
using TestFramework.Azure;
using TestFramework.Core.Environment.Graph;
using TestFramework.Azure.StorageAccount;
using TestFramework.Azure.DB.CosmosDb;
using TestFramework.Azure.ServiceBus;
using TestFramework.Core.Environment;
using TestFramework.Core.Logging;
using TestFramework.Core.Variables;

namespace TestFramework.Container.Azure.Components;

internal sealed class FunctionAppEnvComponent(DockerAzureEnvironment owner) : DockerAzureEnvComponent
{
    private const string FunctionAppRoot = "/home/site/wwwroot";

    // Where the Functions host images read the host's keys when AzureWebJobsSecretStorageType is "files".
    private const string HostSecretsPath = "/azure-functions-host/Secrets/host.json";
    private static readonly TimeSpan FunctionAppReadyTimeout = TimeSpan.FromMinutes(4);

    public override EnvComponentIdentifier Id => DockerAzureEnvironment.FunctionAppComponentId;

    /// <summary>
    /// The emulators the resolved Function Apps actually bind to, plus the network.
    /// </summary>
    /// <remarks>
    /// This property reads resolution state and must not be consulted before
    /// <see cref="DockerAzureEnvironment.ResolveComponents"/> has run: it then degrades to the network component alone.
    /// That is safe because <see cref="CreateAsync"/> early-returns when no Function App resolved.
    /// </remarks>
    public override IReadOnlyList<EnvComponentIdentifier> Dependencies => owner.GetFunctionAppComponentDependencies();

    public override async Task<object?> CreateAsync(IEnvironmentProvider environment, RunContext context)
    {
        DockerAzureEnvironment dockerEnvironment = GetDockerEnvironment(environment);
        if (dockerEnvironment.UsedFunctionAppIdentifiers.Count == 0)
            return new FunctionAppComponentState([]);

        EnvComponentResourceGuard.EnsureSupplied(context, AzureResourceKinds.FunctionAppKind, dockerEnvironment.UsedFunctionAppIdentifiers, "Function App environment setup");
        INetwork network = StateOf<INetwork>(context, DockerAzureEnvironment.NetworkComponentId);
        DockerEndpointMap endpointMap = dockerEnvironment.GetEndpointMap();

        dockerEnvironment.LogPendingResolutionSummary(context.Logger);

        // Preparation stays serial: it reads and seeds config stores, which are guarded on creation but
        // not on access, and it costs nothing next to a container start.
        List<PlannedFunctionApp> planned = [];
        foreach (string identifier in dockerEnvironment.UsedFunctionAppIdentifiers.OrderBy(x => x, StringComparer.Ordinal))
            planned.Add(await PrepareFunctionAppAsync(dockerEnvironment, context, identifier).ConfigureAwait(false));

        IReadOnlyList<StartedFunctionApp> started = await ContainerStartCoordinator.StartAllAsync(
            planned,
            (plan, token) => StartFunctionAppAsync(plan, network, endpointMap, context.Logger, token),
            result => result.Container,
            context.Logger,
            context.Deadline.Token).ConfigureAwait(false);

        // Published once every start has settled, so a half-started set never advertises addresses.
        foreach (StartedFunctionApp app in started)
        {
            PublishOn(context).Produce(
                AzureResourceKinds.FunctionAppKind,
                app.Identifier,
                ValueNames.BaseUrl,
                ResourceVantage.Host,
                app.BaseUrl);

            // The keys the container was started with. Published, not just declared, so they take precedence over
            // whatever a configuration entry says: the run calls the host with the key the host holds.
            PublishOn(context).Produce(AzureResourceKinds.FunctionAppKind, app.Identifier, AzureResourceKinds.CodeValue, app.Keys.Code);
            PublishOn(context).Produce(AzureResourceKinds.FunctionAppKind, app.Identifier, AzureResourceKinds.AdminCodeValue, app.Keys.AdminCode);
        }

        return new FunctionAppComponentState(started);
    }

    private static async Task<PlannedFunctionApp> PrepareFunctionAppAsync(
        DockerAzureEnvironment dockerEnvironment,
        RunContext context,
        string identifier)
    {
        ScopedLogger logger = context.Logger;
        CancellationToken cancellationToken = context.Deadline.Token;

        FunctionAppDefinitionDescriptor descriptor = dockerEnvironment.GetRequiredFunctionAppDescriptor(identifier);
        DockerFunctionAppRegistration registration = descriptor.Registration;

        // The plan states where the payload comes from, and names the derivation behind every value it
        // worked out, before anything is published or mounted.
        ContainerSourcePlan plan = await ContainerSourceResolver.PlanAsync(registration.Source, cancellationToken).ConfigureAwait(false);
        EnsureMountable(plan, identifier);
        plan = await ContainerImageBuilder.BuildAsync(plan, identifier, logger, cancellationToken).ConfigureAwait(false);

        string payloadDirectory = plan.OutputDirectory
            ?? throw new FrameworkConfigurationException($"The source of Function App '{identifier}' ({registration.DescribeSource()}) produced no directory to mount into the Functions host.");

        EnsureFunctionAppPayload(payloadDirectory, identifier);

        string image = ResolveHostImage(registration, plan, identifier, logger);

        // Recorded on the run like the four emulator images: the host tag is derived (or defaulted)
        // rather than stated, so a run that passed could not otherwise say which host proved it.
        context.EffectiveSettings.Record(ImageSource, $"functionapp:{identifier}:Image", image);

        Dictionary<string, string> appSettings = BuildAppSettings(dockerEnvironment, context, descriptor, logger);
        appSettings["AzureFunctionsJobHost__Logging__Console__IsEnabled"] = "true";
        appSettings["AzureWebJobsScriptRoot"] = FunctionAppRoot;
        appSettings["FUNCTIONS_WORKER_RUNTIME"] = "dotnet-isolated";
        appSettings["ASPNETCORE_URLS"] = "http://0.0.0.0:80";
        appSettings["PORT"] = "80";
        appSettings["WEBSITES_PORT"] = "80";

        // The host reads its keys from the secrets file the container starts with, instead of generating keys of
        // its own into storage where nothing in the run could read them.
        appSettings["AzureWebJobsSecretStorageType"] = "files";
        logger.LogInformation("Function App '{0}' app settings keys: {1}", identifier, string.Join(", ", appSettings.Keys.OrderBy(x => x, StringComparer.Ordinal)));

        return new PlannedFunctionApp(identifier, image, payloadDirectory, appSettings, plan, registration.Keys);
    }

    /// <summary>
    /// Chooses the Functions host image that can actually run this payload.
    /// </summary>
    /// <param name="registration">The registration, which may have named an image itself.</param>
    /// <param name="plan">The carried-out source plan, which knows what the payload was built for.</param>
    /// <param name="identifier">The Function App identifier, for log and error output.</param>
    /// <exception cref="FrameworkConfigurationException">A declared image cannot run the payload.</exception>
    /// <remarks>
    /// A Functions host image carries exactly one .NET runtime. Mounting an application built for a
    /// different one produces no useful failure: the container starts, the host starts, the worker
    /// exits with code 150, and the host then sits there not answering until the readiness timeout
    /// expires -- with the real reason ("To install missing framework...") visible only inside the
    /// container log. So the framework is matched here, before anything starts.
    ///
    /// An image the caller named is never overridden; it is only checked, because a caller naming a
    /// private or pinned image knows things this does not. What is checked is the one thing that can
    /// be read off both: the runtime version.
    /// </remarks>
    /// <param name="logger">The run's logger.</param>
    private static string ResolveHostImage(
        DockerFunctionAppRegistration registration,
        ContainerSourcePlan plan,
        string identifier,
        ScopedLogger logger)
    {
        if (plan.TargetFramework is not { Length: > 0 } targetFramework)
            return registration.Image;

        string? matching = DockerAzureDefaults.FunctionAppImageFor(targetFramework);
        if (matching is null)
            return registration.Image;

        if (!registration.ImageWasDeclared)
        {
            if (!string.Equals(matching, registration.Image, StringComparison.Ordinal))
                logger.LogInformation("Function App '{0}' runs on '{1}', matched to the '{2}' its payload was built for.", identifier, matching, targetFramework);

            return matching;
        }

        // Declared, so it stands -- but a version that cannot run the payload is worth saying now
        // rather than letting it surface as four minutes of silence.
        if (!registration.Image.EndsWith($"-dotnet-isolated{targetFramework[3..]}", StringComparison.OrdinalIgnoreCase)
            && registration.Image.StartsWith(DockerAzureDefaults.FunctionAppImageRepository, StringComparison.OrdinalIgnoreCase))
        {
            throw new FrameworkConfigurationException(
                $"Function App '{identifier}' is built for '{targetFramework}', and the host image '{registration.Image}' carries a different .NET runtime.")
            {
                RecoverySteps = [
                    $"Use '{matching}', which carries the runtime this payload needs.",
                    "Or build the Function App for the framework the declared image carries.",
                    "A Functions host image bundles one runtime: a mismatch starts the container, fails the worker with exit code 150, and then answers nothing until the readiness timeout expires.",
                ],
            };
        }

        return registration.Image;
    }

    /// <summary>
    /// Rejects a source whose result could not be mounted into the Functions host.
    /// </summary>
    /// <remarks>
    /// A Function App is not an application that starts itself. The Functions host image is the thing
    /// that runs, and the application is mounted into it at <c>/home/site/wwwroot</c>. A strategy that
    /// produces an image rather than a directory therefore has nothing this component can use, and a
    /// source that names an existing image has the same problem.
    /// </remarks>
    private static void EnsureMountable(ContainerSourcePlan plan, string identifier)
    {
        if (plan.Kind == ContainerSourceKind.Image)
        {
            throw new FrameworkConfigurationException(
                $"Function App '{identifier}' declares an image source, and a Function App payload is mounted into the Functions host image rather than run as one.")
            {
                RecoverySteps = [
                    "Declare the payload with ContainerSource.Project(\"...\").BuiltOnHost() or ContainerSource.Directory(\"...\").",
                    "To change the Functions host image itself, override Image on the definition.",
                ],
            };
        }

        if (plan.Kind == ContainerSourceKind.Project && plan.Strategy != ContainerBuildStrategy.HostPublish)
        {
            throw new FrameworkConfigurationException(
                $"Function App '{identifier}' builds its project with '{plan.Strategy}', which produces an image, and a Function App payload has to be a directory to mount into the Functions host.")
            {
                RecoverySteps = ["Call BuiltOnHost() on the source, which publishes to a directory."],
            };
        }
    }

    /// <summary>
    /// Refuses to mount a directory the Functions host would reject.
    /// </summary>
    /// <remarks>
    /// A host started on a payload with no <c>host.json</c> comes up and then reports no functions at
    /// all, which reads as a broken test rather than a missing file.
    /// </remarks>
    private static void EnsureFunctionAppPayload(string payloadDirectory, string identifier)
    {
        if (File.Exists(Path.Combine(payloadDirectory, "host.json")))
            return;

        throw new FrameworkConfigurationException(
            $"The payload for Function App '{identifier}' at '{payloadDirectory}' has no host.json, so the Functions host would start with no functions.")
        {
            RecoverySteps = [
                "Check that the project is an Azure Functions project and that host.json is copied to the output.",
                "Build or publish the project before starting the container environment.",
            ],
        };
    }

    private static async Task<StartedFunctionApp> StartFunctionAppAsync(
        PlannedFunctionApp plan,
        INetwork network,
        DockerEndpointMap endpointMap,
        ScopedLogger logger,
        CancellationToken cancellationToken)
    {
        ContainerBuilder builder = new ContainerBuilder(plan.Image)
            .WithNetwork(network)
            .WithPortBinding(80, true)
            .WithCreateParameterModifier(ContainerPortBinding.Apply)
            .WithBindMount(plan.PayloadDirectory, FunctionAppRoot, AccessMode.ReadOnly)
            .WithResourceMapping(plan.Keys.ToHostSecretsFile(plan.Identifier), HostSecretsPath);

        foreach ((string key, string value) in plan.AppSettings)
            builder = builder.WithEnvironment(key, value);

        IContainer container = builder.Build();
        logger.LogInformation("Function App '{0}' starting image '{1}' with mount '{2}' -> '{3}'.", plan.Identifier, plan.Image, plan.PayloadDirectory, FunctionAppRoot);

        return await ContainerStartup.BringUpAsync(container, logger, async () =>
        {
            await container.StartAsync(cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Function App '{0}' container '{1}' started. Waiting for host readiness.", plan.Identifier, container.Id);

            string baseUrl = endpointMap.GetFunctionAppBaseUrl(container);
            await ContainerReadiness.WaitForHttpAsync(new Uri(baseUrl), "admin/host/status", FunctionAppReadyTimeout, $"Function App '{plan.Identifier}'", logger, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Function App '{0}' is reachable at '{1}'.", plan.Identifier, baseUrl);

            return new StartedFunctionApp(plan.Identifier, container, baseUrl, plan.PayloadDirectory, plan.Plan, plan.Keys);
        }).ConfigureAwait(false);
    }

    private sealed record PlannedFunctionApp(string Identifier, string Image, string PayloadDirectory, IReadOnlyDictionary<string, string> AppSettings, ContainerSourcePlan Plan, FunctionAppKeys Keys);

    private sealed record StartedFunctionApp(string Identifier, IContainer Container, string BaseUrl, string PayloadDirectory, ContainerSourcePlan Plan, FunctionAppKeys Keys);

    private sealed record FunctionAppComponentState(IReadOnlyList<StartedFunctionApp> Apps);

    public override async Task DeconstructAsync(object? state, IEnvironmentProvider environment, RunContext context)
    {
        if (state is not FunctionAppComponentState functionAppState)
            return;

        foreach (StartedFunctionApp app in functionAppState.Apps)
        {
            await ContainerLogCapture.CaptureAsync(app.Container, $"Function App '{app.Identifier}'", context.Logger, context.Deadline.Token).ConfigureAwait(false);

            // The CLI route first, like every other container teardown in the family: disposing
            // through the client can leave a container behind when the daemon is busy.
            await ContainerDockerCommands.ForceRemoveContainerAsync(app.Container, context.Deadline.Token).ConfigureAwait(false);

            // A publish this run made into the temp directory is the run's litter. A directory the
            // caller named, or a project's own build output, is not.
            if (app.Plan.Kind == ContainerSourceKind.Project && app.Plan.Strategy == ContainerBuildStrategy.HostPublish)
                DeletePublishOutput(app.PayloadDirectory, context.Logger);
        }
    }

    private static void DeletePublishOutput(string directory, ScopedLogger logger)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A temporary directory left behind is untidy, never a reason to fail a run.
            logger.LogWarning($"The published output '{directory}' could not be removed: {exception.Message}");
        }
    }

    /// <summary>
    /// The settings the Functions host is started with, which name every resource it binds to.
    /// </summary>
    /// <remarks>
    /// Asked of the run rather than of the configuration store. These are peer containers that started in
    /// this same setup, on ports the operating system chose, and a store holds what a person declared - so
    /// reading the store here is how a host used to be handed a default port and a blank connection string.
    /// Every address is asked for from the network's viewpoint: a coordinate the test process can reach is not
    /// one this container can, and each emulator publishes both.
    /// </remarks>
    private static Dictionary<string, string> BuildAppSettings(DockerAzureEnvironment dockerEnvironment, RunContext context, FunctionAppDefinitionDescriptor descriptor, ScopedLogger? logger = null)
    {
        DockerFunctionAppRegistration registration = descriptor.Registration;
        Dictionary<string, string> settings = new(StringComparer.OrdinalIgnoreCase)
        { ["AzureWebJobsFeatureFlags"] = "EnableWorkerIndexing" };

        foreach ((string key, string value) in registration.AdditionalSettings)
            settings[key] = value;

        foreach (FunctionAppResourceBinding binding in descriptor.ResourceBindings)
        {
            IReadOnlyDictionary<FunctionAppSetting, string?> values = BindingValues(binding, context);
            foreach ((FunctionAppSetting setting, string settingName) in binding.SettingNames)
            {
                if (values.TryGetValue(setting, out string? value) && !string.IsNullOrWhiteSpace(value))
                    settings[settingName] = value;
                else
                    logger?.LogWarning($"Identifier '{binding.ResourceIdentifier}' does not define a {setting}, so Function App setting '{settingName}' was not populated.");
            }

            foreach ((string settingName, string value) in binding.DeclaredSettings)
                settings[settingName] = value;
        }

        // The app's own settings, every key of them: resource values from inside the network, declared units by
        // name, kept keys as the file has them. Written in the '__' form an environment variable can carry.
        if (descriptor.AppConfig is { } appConfig)
        {
            foreach ((string key, string value) in appConfig.Render(valueRef => context.Values.Require(valueRef, ResourceVantage.Network)))
                settings[key.Replace(":", "__", StringComparison.Ordinal)] = value;
        }

        return settings;
    }

    /// <summary>What one bound resource can hand the app, each value as the container sees it.</summary>
    /// <remarks>
    /// Every address is the one its emulator published for the network, so nothing here parses a connection string
    /// and patches it: the component that started the container is the one that knows where it answers.
    /// </remarks>
    private static IReadOnlyDictionary<FunctionAppSetting, string?> BindingValues(FunctionAppResourceBinding binding, RunContext context)
    {
        switch (binding.Kind)
        {
            case FunctionAppResourceBindingKind.StorageAccount:
                StorageAccountConfig storage = context.Configured<StorageAccountConfig>(binding.ResourceIdentifier);
                string storageConnection = NetworkConnection(context, AzureResourceKinds.StorageAccount, binding.ResourceIdentifier);
                return new Dictionary<FunctionAppSetting, string?>
                {
                    [FunctionAppSetting.Connection] = storageConnection,
                    [FunctionAppSetting.HostStorage] = storageConnection,
                    [FunctionAppSetting.BlobContainerName] = storage.BlobContainerName,
                    [FunctionAppSetting.TableName] = storage.TableName,
                };
            case FunctionAppResourceBindingKind.CosmosDb:
                CosmosDbConfig cosmos = context.Configured<CosmosDbConfig>(binding.ResourceIdentifier);
                return new Dictionary<FunctionAppSetting, string?>
                {
                    [FunctionAppSetting.Connection] = NetworkConnection(context, AzureResourceKinds.CosmosDb, binding.ResourceIdentifier),
                    [FunctionAppSetting.DatabaseName] = cosmos.DatabaseName,
                    [FunctionAppSetting.ContainerName] = cosmos.ContainerName,
                };
            case FunctionAppResourceBindingKind.SqlDatabase:
                return new Dictionary<FunctionAppSetting, string?>
                {
                    [FunctionAppSetting.Connection] = NetworkConnection(context, AzureResourceKinds.SqlDatabase, binding.ResourceIdentifier),
                    [FunctionAppSetting.DatabaseName] = context.Configured<SqlDatabaseConfig>(binding.ResourceIdentifier).DatabaseName,
                };
            case FunctionAppResourceBindingKind.ServiceBusTrigger:
            case FunctionAppResourceBindingKind.ServiceBusReply:
                return new Dictionary<FunctionAppSetting, string?>
                {
                    [FunctionAppSetting.Connection] = NetworkConnection(context, AzureResourceKinds.ServiceBus, binding.ResourceIdentifier),
                    [FunctionAppSetting.EntityName] = binding.ServiceBusEndpoint?.EntityName,
                    [FunctionAppSetting.SubscriptionName] = binding.ServiceBusEndpoint?.SubscriptionName,
                };
            default:
                throw new ArgumentOutOfRangeException(nameof(binding), binding.Kind, "Unknown Function App binding kind.");
        }
    }

    private static string NetworkConnection(RunContext context, string kind, string identifier)
        => context.Values.Require(ValueRef.For(kind, identifier, ValueNames.ConnectionString), ResourceVantage.Network);
}