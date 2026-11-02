using Microsoft.EntityFrameworkCore;
using System;
using System.Threading.Tasks;
using TestFramework.Azure.Configuration.SpecificConfigs;
using TestFramework.Azure.DB.SqlDatabase;
using TestFramework.Azure.Identifier;
using TestFramework.Config;
using TestFramework.Core.Exceptions;
using TestFramework.Core.Steps;

namespace TestFramework.Container.Azure;

/// <summary>
/// Hands SQL row artifacts the context of the definition that declares their database.
/// </summary>
/// <remarks>
/// A <see cref="DockerSqlDatabaseDefinition{TContext}"/> names its context once, and the environment creates the schema
/// from it; reading and writing rows through the same context means the test registers nothing a second time. A
/// database no such definition declares is handed to whatever <c>AddSqlArtifactContexts</c> registered, as before.
/// </remarks>
internal sealed class EnvironmentSqlDbContextResolver(DockerAzureEnvironment environment, IServiceProvider baseServices) : ISqlDbContextResolver
{
    public DbContext Resolve(RunContext context, SqlDatabaseIdentifier identifier)
    {
        if (environment.SqlDefinitionFor(identifier) is { } definition
            && definition.CreateSchemaContext(context.Configured<SqlDatabaseConfig>(identifier).ConnectionString) is { } dbContext)
        {
            return dbContext;
        }

        return Fallback(identifier).Resolve(context, identifier);
    }

    /// <summary>
    /// Nothing to do for a database the environment owns: its schema was created when the SQL container started and
    /// after the reset.
    /// </summary>
    public Task EnsureReadyAsync(RunContext context, DbContext dbContext, SqlDatabaseIdentifier identifier)
        => environment.SqlDefinitionFor(identifier) is { OwnsSchema: true }
            ? Task.CompletedTask
            : Fallback(identifier).EnsureReadyAsync(context, dbContext, identifier);

    private ISqlDbContextResolver Fallback(SqlDatabaseIdentifier identifier)
        => baseServices.GetService(typeof(ISqlDbContextResolver)) as ISqlDbContextResolver
            ?? throw new FrameworkConfigurationException($"No EF Core context is known for SQL database '{identifier}', so its rows cannot be read or written.")
            {
                RecoverySteps =
                [
                    $"Declare the database with a DockerSqlDatabaseDefinition<TContext> for '{identifier}'.",
                    "Or register a context with services.AddSqlArtifactContexts(...).",
                ],
            };
}
