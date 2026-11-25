using Signum.Engine.Sync;
using Signum.Utilities.ExpressionTrees;
using Signum.Utilities.Reflection;

namespace Signum.Isolation;

public static partial class IsolationLogic
{
    // The runtime policy is stable until restart, including during unrelated cache resets.
    static Lazy<HashSet<Lite<IsolationEntity>>> inactiveIsolations = new(() =>
    {
        using (ExecutionMode.Global())
        using (ExecutionMode.DisableCache())
        using (new EntityCache(EntityCacheType.ForceNewSealed))
        using (var tr = Transaction.ForceNew())
        {
            var result = Database.Query<IsolationEntity>().Where(i => i.Inactive)
                .Select(i => i.ToLite()).ToHashSet();
            tr.Commit();
            return result;
        }
    });

    public static bool IsInactive(Lite<IsolationEntity>? isolation)
    {
        return isolation != null && IsStarted && inactiveIsolations.Value.Contains(isolation);
    }

    public static void AssertActive(Lite<IsolationEntity>? isolation)
    {
        if (IsInactive(isolation))
            throw new InvalidOperationException(IsolationMessage.Isolation0IsInactive.NiceToString(isolation));
    }

    public static void AssertVisible(Entity entity)
    {
        if (IsInactive(entity.TryIsolation()))
            throw new EntityNotFoundException(entity.GetType(), entity.Id);
    }

    internal static FilterQueryResult<T>? GetInactiveFilter<T>() where T : Entity
    {
        if (!IsStarted)
            return null;

        var excluded = inactiveIsolations.Value.ToArray();
        if (excluded.Length == 0)
            return null;

        Expression<Func<T, bool>> filter = e => e.Mixin<IsolationMixin>().Isolation == null || !excluded.Contains(e.Mixin<IsolationMixin>().Isolation!);
        var contexts = Schema.Current.BackgroundExecutionContexts.TryGetC(typeof(T));
        if (contexts == null)
            return new FilterQueryResult<T>(filter, e => !IsInactive(e.Mixin<IsolationMixin>().Isolation));

        var body = filter.Body;
        foreach (var context in contexts)
        {
            var value = ExpressionReplacer.Replace(context.Body, new() { { context.Parameters[0], filter.Parameters[0] } });
            foreach (var type in Schema.Current.Tables.Keys.Where(t => context.ReturnType.IsAssignableFrom(t) &&
                MixinDeclarations.IsDeclared(t, typeof(IsolationMixin))))
            {
                var mixin = Expression.Call(Expression.Convert(value, type),
                    ReflectionTools.GetMethodInfo((Entity e) => e.Mixin<IsolationMixin>()));
                var isolation = Expression.Property(mixin, nameof(IsolationMixin.Isolation));
                Expression<Func<Lite<IsolationEntity>?, bool>> allowed = iso => iso == null || !excluded.Contains(iso);
                var allowedBody = ExpressionReplacer.Replace(allowed.Body, new() { { allowed.Parameters[0], isolation } });
                body = Expression.AndAlso(body, Expression.OrElse(Expression.Not(Expression.TypeIs(value, type)), allowedBody));
            }
        }

        filter = Expression.Lambda<Func<T, bool>>(body, filter.Parameters);
        // Lite execution contexts need not be materialized in a cached entity.
        return new FilterQueryResult<T>(filter, e => Database.Query<T>().Where(filter).Any(row => row.Id == e.Id));
    }

    static SqlPreCommandSimple? GetInactiveCacheFilter(Table table, string alias)
    {
        if (!IsStarted || table.Mixins == null || !table.Mixins.TryGetValue(typeof(IsolationMixin), out var mixin))
            return null;

        var excluded = inactiveIsolations.Value.OrderBy(i => i.Id).ToArray();
        if (excluded.Length == 0)
            return null;

        var column = (IColumn)mixin.GetField(ReflectionTools.GetPropertyInfo((IsolationMixin m) => m.Isolation));
        var parameters = excluded.Select((iso, i) => Connector.Current.ParameterBuilder.CreateReferenceParameter(
            $"@inactive_{alias}_{i}", iso.Id, column)).ToList();
        var name = alias + "." + column.Name.SqlEscape(Schema.Current.Settings.IsPostgres);
        var predicate = name + " NOT IN (" + parameters.ToString(p => p.ParameterName, ", ") + ")";
        if (column.Nullable.ToBool())
            predicate = name + " IS NULL OR " + predicate;

        return new SqlPreCommandSimple(predicate, parameters);
    }
}
