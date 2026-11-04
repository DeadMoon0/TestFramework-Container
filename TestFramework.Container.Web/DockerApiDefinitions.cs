using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using TestFramework.Container.Sources;
using TestFramework.Core.Environment.Graph;
using TestFramework.Core.Exceptions;
using TestFramework.Web.Identifier;
using TestFramework.Web.Sql;
using TestFramework.Web.Stub;

namespace TestFramework.Container.Web;

/// <summary>
/// Declares an application served by a container the environment starts.
/// </summary>
/// <example>
/// <code>
/// internal sealed class OrdersApiDefinition : DockerApiDefinition
/// {
///     public override ApiIdentifier Identifier =&gt; "orders";
///
///     public override ContainerSource Source =&gt; ContainerSource.Project("../OrdersApi/OrdersApi.csproj");
///
///     protected override void Configure(DockerApiBuilder builder) =&gt; builder
///         .WithHealthPath("/health")
///         .UseSql&lt;SalesSqlDefinition&gt;("ConnectionStrings:Sales");
/// }
/// </code>
/// </example>
public abstract class DockerApiDefinition : DockerWebDefinition
{
    /// <summary>
    /// The API identifier timelines use to reach this application.
    /// </summary>
    public abstract ApiIdentifier Identifier { get; }

    /// <summary>
    /// Where the application comes from: an image, a project the framework builds, or a directory.
    /// </summary>
    public abstract ContainerSource Source { get; }

    /// <summary>
    /// Declares the settings, dependencies and readiness of the application.
    /// </summary>
    /// <param name="builder">The builder collecting the declaration.</param>
    protected abstract void Configure(DockerApiBuilder builder);

    /// <summary>
    /// Builds the declaration this definition describes.
    /// </summary>
    /// <exception cref="FrameworkConfigurationException">The declaration is inconsistent.</exception>
    public DockerApiSpec Build()
    {
        DockerApiBuilder builder = new(GetType());
        Configure(builder);
        return builder.Build();
    }
}

/// <summary>
/// Collects how one application is run.
/// </summary>
/// <param name="definitionType">The definition being configured, named in error messages.</param>
public sealed class DockerApiBuilder(Type definitionType)
{
    private readonly Dictionary<string, string> _settings = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _environmentVariables = new(StringComparer.Ordinal);
    private readonly List<DockerApiSqlBinding> _sqlBindings = [];
    private readonly List<DockerApiStubBinding> _stubBindings = [];
    private AppConfigBinding? _appConfig;
    private string _environmentName = DockerWebDefaults.ApiEnvironmentName;
    private string? _healthPath = DockerWebDefaults.ApiHealthPath;
    private string? _image;
    private int _internalPort = DockerWebDefaults.ApiInternalPort;
    private TimeSpan _readinessTimeout = DockerWebDefaults.ApiReadinessTimeout;

    /// <summary>
    /// Sets the hosting environment name, which selects the generated settings file.
    /// </summary>
    /// <param name="environmentName">The environment name, for example <c>Testing</c>.</param>
    public DockerApiBuilder WithEnvironmentName(string environmentName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentName);
        _environmentName = environmentName;
        return this;
    }

    /// <summary>
    /// Sets the path probed until the application answers, and reported to liveness steps.
    /// </summary>
    /// <param name="healthPath">The path, relative to the base address.</param>
    public DockerApiBuilder WithHealthPath(string healthPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(healthPath);
        _healthPath = healthPath.StartsWith('/') ? healthPath : $"/{healthPath}";
        return this;
    }

    /// <summary>
    /// Accepts any HTTP answer as readiness, for an application with no health endpoint.
    /// </summary>
    public DockerApiBuilder WithoutHealthCheck()
    {
        _healthPath = null;
        return this;
    }

    /// <summary>
    /// Overrides the runtime image. By default it follows the framework the application was built for.
    /// </summary>
    /// <param name="image">The image to run.</param>
    public DockerApiBuilder WithImage(string image)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(image);
        _image = image;
        return this;
    }

    /// <summary>
    /// Sets the port the application listens on inside the container.
    /// </summary>
    /// <param name="internalPort">The container port.</param>
    public DockerApiBuilder WithPort(int internalPort)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(internalPort);
        _internalPort = internalPort;
        return this;
    }

    /// <summary>
    /// Sets how long to wait for the application to answer before failing the setup.
    /// </summary>
    /// <param name="readinessTimeout">The readiness timeout.</param>
    public DockerApiBuilder WithReadinessTimeout(TimeSpan readinessTimeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(readinessTimeout, TimeSpan.Zero);
        _readinessTimeout = readinessTimeout;
        return this;
    }

    /// <summary>
    /// Adds a configuration value, written to the generated settings file.
    /// </summary>
    /// <param name="path">The configuration path, colon-separated, for example <c>Features:UseFakeClock</c>.</param>
    /// <param name="value">The value.</param>
    public DockerApiBuilder WithSetting(string path, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(value);
        _settings[path] = value;
        return this;
    }

    /// <summary>
    /// Adds an environment variable, for the values that really are environment variables.
    /// </summary>
    /// <param name="name">The variable name.</param>
    /// <param name="value">The value.</param>
    public DockerApiBuilder WithEnvironmentVariable(string name, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(value);
        _environmentVariables[name] = value;
        return this;
    }

    /// <summary>
    /// Points a configuration value at a declared database, using the address containers reach it by.
    /// </summary>
    /// <typeparam name="TDefinition">The database definition to bind to.</typeparam>
    /// <param name="settingPath">The configuration path receiving the connection string.</param>
    /// <remarks>
    /// The application is given the network address of the database, never the host-mapped one the
    /// test process uses. Getting that backwards is the classic container-setup failure.
    /// </remarks>
    public DockerApiBuilder UseSql<TDefinition>(string settingPath)
        where TDefinition : DockerSqlDefinition, new()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingPath);
        _sqlBindings.Add(new DockerApiSqlBinding(new TDefinition().Identifier, settingPath));
        return this;
    }

    /// <summary>
    /// Points a configuration value at a declared stub, using the address containers reach it by.
    /// </summary>
    /// <typeparam name="TStub">The stub definition to bind to.</typeparam>
    /// <param name="settingPath">The configuration path receiving the stub's address.</param>
    /// <remarks>
    /// The application is given the network address of the stub, never the host-mapped one the test
    /// process uses.
    /// </remarks>
    public DockerApiBuilder UseStub<TStub>(string settingPath)
        where TStub : StubDefinition, new()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingPath);
        _stubBindings.Add(new DockerApiStubBinding(new TStub().Identifier, settingPath));
        return this;
    }

    /// <summary>
    /// Hands the application every one of its own settings, as its settings file lays them out: each key that carries
    /// a resource value gets the value of the resource the map names, from inside the environment's network.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The map says once, for the solution, which keys of the application's settings carry which resource - and the
    /// settings say which keys there are. Nothing is typed twice, and a key the application adds later that the map
    /// does not account for refuses the definition, instead of reaching the container with the value its file has.
    /// The keys are written into the generated settings file.
    /// </para>
    /// <para>
    /// Each resource the map names must be a database or a stub this environment declares; that is checked while the
    /// run is planned. Every key has one writer: a key also set with <see cref="WithSetting"/>,
    /// <see cref="WithEnvironmentVariable"/>, <see cref="UseSql{TDefinition}"/> or <see cref="UseStub{TStub}"/> is
    /// refused, and so is a second map. For an application without a settings file, those remain.
    /// </para>
    /// </remarks>
    /// <typeparam name="TMap">The map of the application's settings onto resources.</typeparam>
    /// <param name="settings">The application's settings, such as <c>AppSettings.FromFile("appsettings.json")</c>.</param>
    /// <exception cref="FrameworkConfigurationException">The map does not account for every key, or the settings are
    /// already mapped.</exception>
    public DockerApiBuilder UseAppConfig<TMap>(AppSettings settings)
        where TMap : AppConfigMap, new()
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (_appConfig is not null)
        {
            throw new FrameworkConfigurationException($"'{definitionType.Name}' already maps its application's settings with {_appConfig.MapName} ('{_appConfig.Settings.Source}'); {typeof(TMap).Name} would be a second writer of the same application.")
            {
                RecoverySteps = ["Map the application's settings with one map: an application has one settings file, and one map accounts for all of it."],
            };
        }

        _appConfig = new TMap().Bind(settings);
        return this;
    }

    /// <summary>
    /// Validates and returns the collected declaration.
    /// </summary>
    /// <exception cref="FrameworkConfigurationException">The declaration is inconsistent.</exception>
    public DockerApiSpec Build()
    {
        if (_appConfig is { } appConfig)
        {
            // One writer per key, compared as configuration compares them: without regard to case, and with '__' as ':'.
            string[] written = [.. appConfig.Settings.Values.Keys
                .Where(key => _settings.Keys.Concat(BoundPaths).Concat(_environmentVariables.Keys).Any(other => SameKey(other, key)))
                .Order(StringComparer.OrdinalIgnoreCase)];

            if (written.Length > 0)
            {
                throw new FrameworkConfigurationException($"'{definitionType.Name}' writes {string.Join(", ", written.Select(key => $"'{key}'"))} both from its application's settings, which {appConfig.MapName} maps, and with WithSetting, WithEnvironmentVariable, UseSql or UseStub, so the value that would win is not obvious.")
                {
                    RecoverySteps = ["Leave the key to the map - Value(...) routes it to a resource, Keep(...) keeps the file's value - and remove the other writer."],
                };
            }
        }

        string[] collisions = [.. BoundPaths
            .Where(path => _settings.ContainsKey(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)];

        if (collisions.Length > 0)
            throw new FrameworkConfigurationException($"'{definitionType.Name}' sets {string.Join(", ", collisions.Select(path => $"'{path}'"))} both directly and from a resource binding, so the value that would win is not obvious. Remove one of the two.");

        string[] duplicateBindings = [.. BoundPaths
            .GroupBy(path => path, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)];

        if (duplicateBindings.Length > 0)
            throw new FrameworkConfigurationException($"'{definitionType.Name}' binds {string.Join(", ", duplicateBindings.Select(path => $"'{path}'"))} to more than one resource.");

        return new DockerApiSpec(
            _image,
            _environmentName,
            _healthPath,
            _internalPort,
            _readinessTimeout,
            _settings,
            _environmentVariables,
            [.. _sqlBindings],
            [.. _stubBindings])
        {
            AppConfig = _appConfig,
        };
    }

    private static bool SameKey(string left, string right)
        => string.Equals(left.Replace("__", ":", StringComparison.Ordinal), right.Replace("__", ":", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);

    private IEnumerable<string> BoundPaths
        => _sqlBindings.Select(binding => binding.SettingPath).Concat(_stubBindings.Select(binding => binding.SettingPath));
}

/// <summary>
/// A configuration value that carries the address of a declared database.
/// </summary>
public sealed record DockerApiSqlBinding
{
    internal DockerApiSqlBinding(SqlIdentifier sqlIdentifier, string settingPath)
    {
        this.SqlIdentifier = sqlIdentifier;
        this.SettingPath = settingPath;
    }

    /// <summary>
    /// The database the value points at.
    /// </summary>
    public SqlIdentifier SqlIdentifier { get; }

    /// <summary>
    /// The configuration path receiving the connection string.
    /// </summary>
    public string SettingPath { get; }
}

/// <summary>
/// A configuration value that carries the address of a declared stub.
/// </summary>
public sealed record DockerApiStubBinding
{
    internal DockerApiStubBinding(StubIdentifier stubIdentifier, string settingPath)
    {
        this.StubIdentifier = stubIdentifier;
        this.SettingPath = settingPath;
    }

    /// <summary>
    /// The stub the value points at.
    /// </summary>
    public StubIdentifier StubIdentifier { get; }

    /// <summary>
    /// The configuration path receiving the base address.
    /// </summary>
    public string SettingPath { get; }
}

/// <summary>
/// How one application is run.
/// </summary>
public sealed record DockerApiSpec
{
    internal DockerApiSpec(string? image, string environmentName, string? healthPath, int internalPort, TimeSpan readinessTimeout, IReadOnlyDictionary<string, string> settings, IReadOnlyDictionary<string, string> environmentVariables, IReadOnlyList<DockerApiSqlBinding> sqlBindings, IReadOnlyList<DockerApiStubBinding> stubBindings)
    {
        this.Image = image;
        this.EnvironmentName = environmentName;
        this.HealthPath = healthPath;
        this.InternalPort = internalPort;
        this.ReadinessTimeout = readinessTimeout;
        this.Settings = settings;
        this.EnvironmentVariables = environmentVariables;
        this.SqlBindings = sqlBindings;
        this.StubBindings = stubBindings;
    }

    /// <summary>
    /// An explicit runtime image, or <see langword="null"/> to follow the built framework.
    /// </summary>
    public string? Image { get; }

    /// <summary>
    /// The hosting environment name.
    /// </summary>
    public string EnvironmentName { get; }

    /// <summary>
    /// The readiness path, or <see langword="null"/> to accept any HTTP answer.
    /// </summary>
    public string? HealthPath { get; }

    /// <summary>
    /// The port the application listens on inside the container.
    /// </summary>
    public int InternalPort { get; }

    /// <summary>
    /// How long to wait for the application to answer.
    /// </summary>
    public TimeSpan ReadinessTimeout { get; }

    /// <summary>
    /// Configuration values written to the generated settings file.
    /// </summary>
    public IReadOnlyDictionary<string, string> Settings { get; }

    /// <summary>
    /// Environment variables passed to the container.
    /// </summary>
    public IReadOnlyDictionary<string, string> EnvironmentVariables { get; }

    /// <summary>
    /// Configuration values carrying database addresses.
    /// </summary>
    public IReadOnlyList<DockerApiSqlBinding> SqlBindings { get; }

    /// <summary>
    /// Configuration values carrying stub addresses.
    /// </summary>
    public IReadOnlyList<DockerApiStubBinding> StubBindings { get; }

    /// <summary>
    /// The application's own settings, mapped onto the environment's resources, or <see langword="null"/> when the
    /// definition maps none.
    /// </summary>
    public AppConfigBinding? AppConfig { get; internal init; }

    /// <summary>
    /// Returns the runtime image for a target framework moniker.
    /// </summary>
    /// <param name="targetFramework">The moniker the application was built for, such as <c>net10.0</c>.</param>
    /// <remarks>
    /// The image follows the application rather than being fixed, so an application that moves to a
    /// newer framework does not silently run on an older runtime. The environment consults this only
    /// when the source plan resolved no runtime image of its own - the plan's answer already honours
    /// <c>WithRuntimeImage(...)</c> and the project's SDK kind, and two deciders once disagreed.
    /// </remarks>
    public string ResolveImage(string targetFramework)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetFramework);

        if (!string.IsNullOrWhiteSpace(Image))
            return Image;

        if (!targetFramework.StartsWith("net", StringComparison.OrdinalIgnoreCase)
            || !double.TryParse(targetFramework[3..], NumberStyles.Number, CultureInfo.InvariantCulture, out _))
        {
            throw new FrameworkConfigurationException(
                $"No runtime image can be derived from the target framework '{targetFramework}'. Call WithImage(\"...\") to name one.");
        }

        return $"{DockerWebDefaults.AspNetImageRepository}:{targetFramework[3..]}";
    }

    /// <summary>
    /// Returns a readable description of the declaration.
    /// </summary>
    public override string ToString()
        => $"{EnvironmentName} on port {InternalPort} ({Settings.Count} setting(s), {SqlBindings.Count} database binding(s), {StubBindings.Count} stub binding(s))";
}
