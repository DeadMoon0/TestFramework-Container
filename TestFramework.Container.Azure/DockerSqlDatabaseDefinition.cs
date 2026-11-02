using TestFramework.Azure.Configuration.SpecificConfigs;
using Microsoft.EntityFrameworkCore;
using TestFramework.Azure.Identifier;
using TestFramework.Core.Exceptions;

namespace TestFramework.Container.Azure;

/// <summary>
/// A SQL database served by the SQL Server container.
/// </summary>
/// <remarks>
/// When <see cref="DatabaseName"/> is set, the definition declares a SQL database configuration for
/// <see cref="Identifier"/> to the run; its connection string is replaced by the address SQL Server publishes.
/// </remarks>
public abstract class DockerSqlDatabaseDefinition : DockerAzureDefinition
{
    /// <summary>
    /// The SQL database identifier steps and configuration refer to.
    /// </summary>
    public abstract SqlDatabaseIdentifier Identifier { get; }

    /// <summary>
    /// The database name declared in the configuration, or <c>null</c> to declare no configuration.
    /// </summary>
    protected virtual string? DatabaseName => null;

    /// <summary>
    /// A context over this database, whose model the environment creates the schema from - or <see langword="null"/>
    /// for a database whose schema someone else owns, such as the application under test.
    /// </summary>
    internal virtual DbContext? CreateSchemaContext(string connectionString) => null;

    /// <summary>
    /// Whether the environment creates this database's schema.
    /// </summary>
    internal virtual bool OwnsSchema => false;

    internal SqlDatabaseConfig BuildConfig(string connectionString) => new()
    {
        ConnectionString = connectionString,
        DatabaseName = DatabaseName ?? throw new FrameworkConfigurationException($"Override '{nameof(DatabaseName)}' on '{GetType().Name}' to provide a SQL database name."),
    };

    internal bool TryCreateDefaultConfig(out SqlDatabaseConfig config)
    {
        if (DatabaseName is null)
        {
            config = default!;
            return false;
        }

        config = BuildConfig(DockerAzureDefaults.PlaceholderConnectionString);
        return true;
    }
}

/// <summary>
/// A SQL database whose schema the environment owns: it is created from <typeparamref name="TContext"/> when the SQL
/// container starts and again after every reset, by its migrations or, when it has none, from its model.
/// </summary>
/// <remarks>
/// The context is declared once, here. SQL row artifacts for <see cref="DockerSqlDatabaseDefinition.Identifier"/> are
/// read and written through the same context, so a test needs no <c>AddSqlArtifactContexts</c> registration for it.
/// </remarks>
/// <typeparam name="TContext">The EF Core context the schema comes from.</typeparam>
public abstract class DockerSqlDatabaseDefinition<TContext> : DockerSqlDatabaseDefinition
    where TContext : DbContext
{
    /// <summary>
    /// Creates the context from options that already point at this run's database.
    /// </summary>
    /// <param name="options">The options, connected to the database.</param>
    /// <returns>The context.</returns>
    protected abstract TContext CreateContext(DbContextOptions<TContext> options);

    internal sealed override bool OwnsSchema => true;

    internal sealed override DbContext CreateSchemaContext(string connectionString)
    {
        DbContextOptionsBuilder<TContext> builder = new();
        builder.UseSqlServer(connectionString);
        return CreateContext(builder.Options);
    }
}
