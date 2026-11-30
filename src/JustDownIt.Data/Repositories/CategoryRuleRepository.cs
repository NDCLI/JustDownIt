using Dapper;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;

namespace JustDownIt.Data.Repositories;

public sealed class CategoryRuleRepository : ICategoryRuleRepository
{
    private readonly SqliteConnectionFactory _connectionFactory;

    public CategoryRuleRepository(SqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    public Task<IReadOnlyList<CategoryRule>> GetAllAsync(CancellationToken ct = default)
    {
        return _connectionFactory.ExecuteWithRetryAsync<IReadOnlyList<CategoryRule>>(async conn =>
        {
            var rows = await conn.QueryAsync<CategoryRule>(new CommandDefinition(
                "SELECT * FROM category_rules ORDER BY priority ASC, category_name ASC;",
                cancellationToken: ct)).ConfigureAwait(false);
            return rows.AsList();
        }, ct);
    }

    public Task UpsertAsync(CategoryRule rule, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rule);

        return _connectionFactory.ExecuteWithRetryAsync(async conn =>
        {
            await conn.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO category_rules (id, category_name, target_directory, priority, rule_type, pattern, is_enabled)
                VALUES (@Id, @CategoryName, @TargetDirectory, @Priority, @RuleType, @Pattern, @IsEnabled)
                ON CONFLICT(id) DO UPDATE SET
                    category_name = excluded.category_name,
                    target_directory = excluded.target_directory,
                    priority = excluded.priority,
                    rule_type = excluded.rule_type,
                    pattern = excluded.pattern,
                    is_enabled = excluded.is_enabled;
                """,
                rule,
                cancellationToken: ct)).ConfigureAwait(false);
        }, ct);
    }

    public Task DeleteAsync(string ruleId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);

        return _connectionFactory.ExecuteWithRetryAsync(async conn =>
        {
            await conn.ExecuteAsync(new CommandDefinition(
                "DELETE FROM category_rules WHERE id = @RuleId;",
                new { RuleId = ruleId },
                cancellationToken: ct)).ConfigureAwait(false);
        }, ct);
    }
}
