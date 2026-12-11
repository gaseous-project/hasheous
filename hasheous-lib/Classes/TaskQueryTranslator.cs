using System.Collections;
using System.Linq.Expressions;
using System.Text;
using hasheous_server.Models.Tasks;

namespace hasheous_server.Classes
{
    /// <summary>
    /// Translates a LINQ predicate over <see cref="QueueItemModel"/> into a parameterised SQL WHERE clause for the <c>Task_Queue</c> table.
    /// Only whitelisted columns are emitted and every value is passed as a parameter.
    /// </summary>
    public static class TaskQueryTranslator
    {
        private static readonly Dictionary<string, string> ColumnMap = new Dictionary<string, string>
        {
            { nameof(QueueItemModel.Id), "id" },
            { nameof(QueueItemModel.CreatedAt), "create_time" },
            { nameof(QueueItemModel.DataObjectId), "dataobjectid" },
            { nameof(QueueItemModel.TaskName), "task_name" },
            { nameof(QueueItemModel.Status), "status" },
            { nameof(QueueItemModel.ClientId), "client_id" },
            { nameof(QueueItemModel.Result), "result" },
            { nameof(QueueItemModel.ErrorMessage), "error_message" },
            { nameof(QueueItemModel.StartedAt), "start_time" },
            { nameof(QueueItemModel.CompletedAt), "completion_time" },
            { nameof(QueueItemModel.ParentTaskId), "parent_task_id" }
        };

        /// <summary>
        /// Builds a complete SELECT statement and its parameters from a predicate and optional ordering/paging.
        /// </summary>
        /// <param name="predicate">The filter; null selects all rows.</param>
        /// <param name="orderBy">Optional property to order by (must be a supported column).</param>
        /// <param name="descending">Order direction when <paramref name="orderBy"/> is supplied.</param>
        /// <param name="limit">Optional maximum number of rows.</param>
        /// <param name="offset">Optional number of rows to skip (requires <paramref name="limit"/>).</param>
        public static (string Sql, Dictionary<string, object> Parameters) Translate(
            Expression<Func<QueueItemModel, bool>>? predicate,
            Expression<Func<QueueItemModel, object?>>? orderBy = null,
            bool descending = false,
            int? limit = null,
            int? offset = null)
        {
            var parameters = new Dictionary<string, object>();
            var sb = new StringBuilder("SELECT * FROM `Task_Queue`");

            if (predicate != null)
            {
                var visitor = new Visitor(predicate.Parameters[0], parameters);
                sb.Append(" WHERE ").Append(visitor.Build(predicate.Body));
            }

            if (orderBy != null)
            {
                Expression body = orderBy.Body;
                if (body is UnaryExpression { NodeType: ExpressionType.Convert } u)
                {
                    body = u.Operand;
                }
                if (body is not MemberExpression m || !ColumnMap.TryGetValue(m.Member.Name, out var col))
                {
                    throw new NotSupportedException("Unsupported order-by expression.");
                }
                sb.Append(" ORDER BY `").Append(col).Append('`').Append(descending ? " DESC" : " ASC");
            }

            if (limit.HasValue)
            {
                sb.Append(" LIMIT ").Append(Math.Max(0, limit.Value));
                if (offset.HasValue)
                {
                    sb.Append(" OFFSET ").Append(Math.Max(0, offset.Value));
                }
            }

            sb.Append(';');
            return (sb.ToString(), parameters);
        }

        private sealed class Visitor
        {
            private readonly ParameterExpression _param;
            private readonly Dictionary<string, object> _parameters;

            public Visitor(ParameterExpression param, Dictionary<string, object> parameters)
            {
                _param = param;
                _parameters = parameters;
            }

            public string Build(Expression e)
            {
                switch (e)
                {
                    case UnaryExpression { NodeType: ExpressionType.Not } not:
                        return $"(NOT {Build(not.Operand)})";

                    case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } conv:
                        return Build(conv.Operand);

                    case BinaryExpression bin:
                        return BuildBinary(bin);

                    case MemberExpression m when IsColumn(m):
                        // bare boolean column is not supported; all columns are non-boolean
                        return Column(m);

                    case MethodCallExpression call:
                        return BuildCall(call);

                    default:
                        return AddParameter(Evaluate(e));
                }
            }

            private string BuildBinary(BinaryExpression bin)
            {
                if (bin.NodeType is ExpressionType.AndAlso or ExpressionType.OrElse)
                {
                    string op = bin.NodeType == ExpressionType.AndAlso ? "AND" : "OR";
                    return $"({Build(bin.Left)} {op} {Build(bin.Right)})";
                }

                string? sqlOp = bin.NodeType switch
                {
                    ExpressionType.Equal => "=",
                    ExpressionType.NotEqual => "<>",
                    ExpressionType.GreaterThan => ">",
                    ExpressionType.GreaterThanOrEqual => ">=",
                    ExpressionType.LessThan => "<",
                    ExpressionType.LessThanOrEqual => "<=",
                    _ => null
                };
                if (sqlOp == null)
                {
                    throw new NotSupportedException($"Unsupported operator {bin.NodeType}.");
                }

                // Handle NULL comparisons
                if (sqlOp is "=" or "<>")
                {
                    bool leftNull = IsNullConstant(bin.Left);
                    bool rightNull = IsNullConstant(bin.Right);
                    if (leftNull || rightNull)
                    {
                        string operand = Build(leftNull ? bin.Right : bin.Left);
                        return $"({operand} IS {(sqlOp == "=" ? "NULL" : "NOT NULL")})";
                    }
                }

                // null-safe equality keeps LINQ semantics when either side is NULL at runtime
                if (sqlOp == "=")
                {
                    return $"({Build(bin.Left)} <=> {Build(bin.Right)})";
                }
                if (sqlOp == "<>")
                {
                    return $"(NOT ({Build(bin.Left)} <=> {Build(bin.Right)}))";
                }

                return $"({Build(bin.Left)} {sqlOp} {Build(bin.Right)})";
            }

            private string BuildCall(MethodCallExpression call)
            {
                // string.Contains / StartsWith / EndsWith on a column
                if (call.Object != null && call.Object.Type == typeof(string) && call.Arguments.Count == 1
                    && call.Method.Name is "Contains" or "StartsWith" or "EndsWith"
                    && call.Object is MemberExpression sm && IsColumn(sm))
                {
                    string value = Convert.ToString(Evaluate(call.Arguments[0])) ?? "";
                    string escaped = value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
                    string pattern = call.Method.Name switch
                    {
                        "Contains" => $"%{escaped}%",
                        "StartsWith" => $"{escaped}%",
                        _ => $"%{escaped}"
                    };
                    return $"({Column(sm)} LIKE {AddParameter(pattern)})";
                }

                // collection.Contains(column) => IN (...)
                if (call.Method.Name == "Contains")
                {
                    Expression? collectionExpr = null;
                    Expression? itemExpr = null;
                    if (call.Object != null && call.Arguments.Count == 1)
                    {
                        collectionExpr = call.Object;
                        itemExpr = call.Arguments[0];
                    }
                    else if (call.Object == null && call.Arguments.Count == 2)
                    {
                        collectionExpr = call.Arguments[0];
                        itemExpr = call.Arguments[1];
                    }

                    if (collectionExpr != null && itemExpr != null && collectionExpr.Type != typeof(string))
                    {
                        while (itemExpr is UnaryExpression { NodeType: ExpressionType.Convert } cu)
                        {
                            itemExpr = cu.Operand;
                        }
                        if (itemExpr is MemberExpression im && IsColumn(im) && Evaluate(collectionExpr) is IEnumerable items)
                        {
                            var names = new List<string>();
                            bool hasNull = false;
                            foreach (var item in items)
                            {
                                if (item == null) { hasNull = true; continue; }
                                names.Add(AddParameter(item));
                            }

                            string column = Column(im);
                            // IN yields NULL for a NULL column; COALESCE keeps the result boolean so negation behaves
                            string inClause = names.Count == 0 ? "0" : $"COALESCE({column} IN ({string.Join(", ", names)}), 0)";
                            return hasNull ? $"({column} IS NULL OR {inClause})" : $"({inClause} = 1)";
                        }
                    }
                }

                throw new NotSupportedException($"Unsupported method call {call.Method.Name}.");
            }

            private bool IsColumn(MemberExpression m)
            {
                Expression? inner = m.Expression;
                // Nullable<T>.Value
                if (m.Member.Name == "Value" && inner is MemberExpression nm && IsColumn(nm))
                {
                    return true;
                }
                return inner == _param && ColumnMap.ContainsKey(m.Member.Name);
            }

            private string Column(MemberExpression m)
            {
                if (m.Member.Name == "Value" && m.Expression is MemberExpression nm && nm.Expression == _param)
                {
                    m = nm;
                }
                return $"`{ColumnMap[m.Member.Name]}`";
            }

            private static bool IsNullConstant(Expression e)
            {
                return e is ConstantExpression { Value: null }
                    || (e is UnaryExpression { NodeType: ExpressionType.Convert } u && IsNullConstant(u.Operand));
            }

            private object? Evaluate(Expression e)
            {
                if (e is ConstantExpression c)
                {
                    return c.Value;
                }
                var parameterFinder = new TaskParameterFinder(_param);
                parameterFinder.Visit(e);
                if (parameterFinder.Found)
                {
                    throw new NotSupportedException($"Unsupported task expression: {e}.");
                }
                return Expression.Lambda(e).Compile().DynamicInvoke();
            }

            private sealed class TaskParameterFinder : ExpressionVisitor
            {
                private readonly ParameterExpression _parameter;

                public TaskParameterFinder(ParameterExpression parameter) => _parameter = parameter;

                public bool Found { get; private set; }

                protected override Expression VisitParameter(ParameterExpression node)
                {
                    if (node == _parameter)
                    {
                        Found = true;
                    }
                    return node;
                }
            }

            private string AddParameter(object? value)
            {
                string name = $"@p{_parameters.Count}";
                object? v = value;
                if (v is Enum) { v = Convert.ToInt32(v); }
                _parameters[name] = v ?? DBNull.Value;
                return name;
            }
        }
    }
}
