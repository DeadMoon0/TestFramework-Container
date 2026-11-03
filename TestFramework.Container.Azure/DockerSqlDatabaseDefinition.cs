using System;
using System.Collections.Generic;
using System.Linq;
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

    /// <summary>
    /// Refuses a database whose schema two definitions create.
    /// </summary>
    /// <remarks>
    /// A context with no migrations creates its tables in one transaction. On a database another context already
    /// created tables in, the first table that exists rolls all of it back, so every other table of the second context
    /// was silently never created. Names are compared without regard to case, as SQL Server compares them.
    /// </remarks>
    /// <param name="owners">Each schema-owning definition with the database it is served by.</param>
    /// <exception cref="FrameworkConfigurationException">Two definitions create the schema of one database.</exception>
    internal static void RefuseSharedSchemaOwnership(IReadOnlyCollection<(DockerSqlDatabaseDefinition Definition, string DatabaseName)> owners)
    {
        foreach (IGrouping<string, (DockerSqlDatabaseDefinition Definition, string DatabaseName)> database in owners.GroupBy(owner => owner.DatabaseName, StringComparer.OrdinalIgnoreCase))
        {
            string[] definitions = [.. database.Select(owner => owner.Definition.GetType().Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
            if (definitions.Length < 2)
                continue;

            throw new FrameworkConfigurationException($"SQL database '{database.Key}' has its schema created by both {string.Join(" and ", definitions)}. The second would find the first one's tables and create none of its own.")
            {
                RecoverySteps =
                [
                    "Give each context a database of its own.",
                    "Or create the schema with one context that maps every table, and declare the other identifier with a plain DockerSqlDatabaseDefinition.",
                ],
            };
        }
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
