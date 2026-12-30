using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace VsLive
{
    /// <summary>
    /// Which part of a method's new source is which part of its old source. The compiler needs it to keep
    /// a lambda the same lambda across an in-place edit. Without it every lambda in an edited method counts as deleted
    /// and new: a callback the game still holds then throws HotReloadException, and each new one adds a static field,
    /// which .NET cannot take in an unloadable build.
    /// </summary>
    sealed class EditMap
    {
        readonly SemanticModel oldModel, newModel;
        readonly Dictionary<SyntaxNode, SyntaxNode> oldOf = new();
        readonly Dictionary<SyntaxNode, string> texts = new();
        readonly List<string> broken = new();
        readonly List<(SyntaxNode Old, SyntaxNode New)> lambdas = new(), suspending = new(), suspensions = new();
        int lost;
        bool resumable = true;

        EditMap(SemanticModel oldModel, SemanticModel newModel) { this.oldModel = oldModel; this.newModel = newModel; }

        /// <summary>
        /// The map for one edited method, and the callbacks in it that the game may still hold and that the new code
        /// cannot serve: each was removed, or uses other variables than when it was made. Lost counts every callback that
        /// ends with this edit, also those nothing holds. The map is null when the method suspends (await, yield) and one
        /// already under way could not go on in the new code; it finishes on the old code.
        /// </summary>
        internal static (Func<SyntaxNode, SyntaxNode> Map, IReadOnlyList<string> Broken, int Lost) Of(CSharpCompilation oldC, CSharpCompilation newC, SyntaxNode oldMember, SyntaxNode newMember)
        {
            var map = new EditMap(oldC.GetSemanticModel(oldMember.SyntaxTree), newC.GetSemanticModel(newMember.SyntaxTree));
            map.PairScope(oldMember, newMember);
            map.CheckSuspended();
            var queries = oldMember.DescendantNodes().OfType<QueryExpressionSyntax>().ToList();
            if (map.resumable)
            {
                foreach (var (o, n) in map.lambdas)
                    if (map.HoldsOthers(o, n)) map.Lose(o, "now uses other variables");
                var kept = map.oldOf.Values.ToHashSet();
                foreach (var q in queries)
                    if (q.DescendantNodes().Any(c => IsQueryPart(c) && !kept.Contains(c)) || map.oldOf.FirstOrDefault(p => p.Value == q.Body).Key?.Parent is not { } now || map.HoldsOthers(q, now))
                        map.LoseQuery(q, "changed");
                return (node => map.oldOf.GetValueOrDefault(node), map.broken, map.lost);
            }
            map.broken.Clear();
            map.lost = 0;
            foreach (var lambda in oldMember.DescendantNodes(n => n == oldMember || !IsLambda(n)).Where(IsLambda)) map.Lose(lambda, "would stop working");
            foreach (var q in queries) map.LoseQuery(q, "would stop working");
            return (null, map.broken, map.lost);
        }

        /// <summary>
        /// Whether the same source calls something else than before: another overload was added, a default value changed,
        /// or a name now stands for something else (a using alias).
        /// </summary>
        internal static bool Rebound(CSharpCompilation oldC, CSharpCompilation newC, SyntaxNode oldNode, SyntaxNode newNode, Func<string, bool> named)
        {
            var a = oldNode.DescendantNodes().OfType<SimpleNameSyntax>().Where(n => named(n.Identifier.Text)).ToList();
            if (a.Count == 0) return false;
            var b = newNode.DescendantNodes().OfType<SimpleNameSyntax>().Where(n => named(n.Identifier.Text)).ToList();
            if (a.Count != b.Count) return true;
            SemanticModel oldM = oldC.GetSemanticModel(oldNode.SyntaxTree), newM = newC.GetSemanticModel(newNode.SyntaxTree);
            static string Said(SemanticModel m, SyntaxNode n)
            {
                var s = m.GetSymbolInfo(n).Symbol;
                return s == null ? "" : (s is ITypeSymbol t ? t.ToDisplayString() : s.OriginalDefinition.GetDocumentationCommentId() ?? s.ToDisplayString())
                    + (s is IMethodSymbol f ? string.Concat(f.Parameters.Select(p => p.HasExplicitDefaultValue ? "|" + (p.ExplicitDefaultValue ?? "null") : p.IsParams ? "|params" : "|")) : "");
            }
            return a.Zip(b).Any(p => Said(oldM, p.First) != Said(newM, p.Second));
        }

        /// <summary>Whether the compiler keeps anything of this method between edits by its place in the source.</summary>
        internal static bool Needs(SyntaxNode member) => member.DescendantNodes().Any(n => IsLambda(n) || IsSuspension(n) || n is QueryExpressionSyntax);

        /// <summary>Whether a method only moved within itself: other line breaks or comments, the same code.</summary>
        internal static bool Moved(SyntaxNode a, SyntaxNode b) => a.ToString() != b.ToString();

        static bool IsLambda(SyntaxNode n) => n is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax;
        static bool IsSuspension(SyntaxNode n) => n is AwaitExpressionSyntax or YieldStatementSyntax
            or CommonForEachStatementSyntax { AwaitKeyword.RawKind: not 0 } or UsingStatementSyntax { AwaitKeyword.RawKind: not 0 } or LocalDeclarationStatementSyntax { AwaitKeyword.RawKind: not 0 };
        static bool IsQueryPart(SyntaxNode n) => n is QueryClauseSyntax or SelectOrGroupClauseSyntax or OrderingSyntax or JoinIntoClauseSyntax or QueryContinuationSyntax;

        // What the compiler asks about: lambdas, the scopes variables live in, the variables, and where a method suspends.
        static bool Asked(SyntaxNode n) => n is StatementSyntax or AnonymousFunctionExpressionSyntax or VariableDeclaratorSyntax or VariableDesignationSyntax
            or ParameterSyntax or AwaitExpressionSyntax or CatchClauseSyntax or CatchDeclarationSyntax or FinallyClauseSyntax or SwitchSectionSyntax
            or SwitchExpressionArmSyntax or ArrowExpressionClauseSyntax or AccessorDeclarationSyntax or QueryClauseSyntax or SelectOrGroupClauseSyntax
            or QueryBodySyntax or QueryContinuationSyntax or JoinIntoClauseSyntax or OrderingSyntax;

        void PairScope(SyntaxNode oldScope, SyntaxNode newScope)
        {
            oldOf[newScope] = oldScope;
            if (BodyOf(oldScope) is { } oldBody && BodyOf(newScope) is { } newBody) oldOf[newBody] = oldBody;
            // A lambda's inside belongs to that lambda: it is paired only once its lambda is.
            static ILookup<(int, int), SyntaxNode> Parts(SyntaxNode scope) => scope.DescendantNodes(n => n == scope || !IsLambda(n)).Where(Asked)
                .ToLookup(n => (n.RawKind, n is BlockSyntax ? n.Parent.RawKind : 0));
            var olds = Parts(oldScope);
            var news = Parts(newScope);
            if (olds.Any(g => g.Any(IsSuspension))) suspending.Add((oldScope, newScope));
            foreach (var group in olds)
            {
                var a = group.ToList();
                var kept = new HashSet<SyntaxNode>();
                foreach (var (o, n) in Align(a, news[group.Key].ToList()))
                {
                    if (IsLambda(o))
                    {
                        if (Signature(oldModel, o) != Signature(newModel, n)) continue;
                        kept.Add(o);
                        PairScope(o, n);
                        lambdas.Add((o, n));
                        continue;
                    }
                    kept.Add(o);
                    oldOf[n] = o;
                    if (IsSuspension(o)) suspensions.Add((o, n));
                }
                foreach (var o in a.Where(o => !kept.Contains(o)))
                    if (IsLambda(o)) Lose(o, "was removed");
                    else if (IsSuspension(o)) resumable = false;
            }
        }

        /// <summary>
        /// A method that waits keeps its variables, and the loops it is in, in fields. The compiler finds them again by
        /// name and place. One it does not find is empty when the method goes on, so such a method finishes on the old code.
        /// </summary>
        void CheckSuspended()
        {
            foreach (var (o, n) in suspending)
            {
                var a = Variables(oldModel, o);
                var b = Variables(newModel, n);
                if (a.Count != b.Count || !b.All(v => oldOf.TryGetValue(v.Key, out var was) && a.TryGetValue(was, out var type) && type == v.Value)) resumable = false;
            }
            foreach (var (o, n) in suspensions)
                if (!Around(n).Select(x => oldOf.GetValueOrDefault(x)).SequenceEqual(Around(o))) resumable = false;
        }

        static Dictionary<SyntaxNode, string> Variables(SemanticModel model, SyntaxNode scope) => scope.DescendantNodes(n => n == scope || !IsLambda(n))
            .Where(n => n is VariableDeclaratorSyntax or SingleVariableDesignationSyntax or CommonForEachStatementSyntax or CatchDeclarationSyntax)
            .ToDictionary(n => n, n => n is CommonForEachStatementSyntax each
                ? $"{model.GetForEachStatementInfo(each).ElementType?.ToDisplayString()} {(each as ForEachStatementSyntax)?.Identifier.Text} in {model.GetTypeInfo(each.Expression).Type?.ToDisplayString()}"
                : model.GetDeclaredSymbol(n) is { } s ? $"{TypeOf(s)} {s.Name}" : "");

        // The statements around a place that keep something while they run.
        static IEnumerable<SyntaxNode> Around(SyntaxNode at) => at.Ancestors().TakeWhile(n => !IsLambda(n) && n is not MemberDeclarationSyntax)
            .Where(n => n is CommonForEachStatementSyntax or UsingStatementSyntax or LockStatementSyntax or TryStatementSyntax or CatchClauseSyntax or FinallyClauseSyntax or SwitchStatementSyntax or FixedStatementSyntax);

        static SyntaxNode BodyOf(SyntaxNode n) => n switch
        {
            AnonymousFunctionExpressionSyntax f => f.Body,
            LocalFunctionStatementSyntax f => (SyntaxNode)f.Body ?? f.ExpressionBody?.Expression,
            BaseMethodDeclarationSyntax m => (SyntaxNode)m.Body ?? m.ExpressionBody?.Expression,
            PropertyDeclarationSyntax p => p.ExpressionBody?.Expression,
            _ => null,
        };

        // ------------------------------------------------------------------ lining up two lists

        /// <summary>Pairs two lists in order: what is the same first, then what is most alike.</summary>
        IEnumerable<(SyntaxNode Old, SyntaxNode New)> Align(List<SyntaxNode> a, List<SyntaxNode> b)
        {
            int start = 0, endA = a.Count, endB = b.Count;
            for (; start < endA && start < endB && Text(a[start]) == Text(b[start]); start++) yield return (a[start], b[start]);
            for (; endA > start && endB > start && Text(a[endA - 1]) == Text(b[endB - 1]); endA--, endB--) yield return (a[endA - 1], b[endB - 1]);
            int n = endA - start, m = endB - start;
            if (n == 0 || m == 0) yield break;
            bool only = n == 1 && m == 1, large = (long)n * m > 40_000;
            var alike = new float[n, m];
            var best = new float[n + 1, m + 1];
            for (int i = n - 1; i >= 0; i--)
                for (int j = m - 1; j >= 0; j--)
                {
                    alike[i, j] = Alike(a[start + i], b[start + j], only, large);
                    best[i, j] = Math.Max(Math.Max(best[i + 1, j], best[i, j + 1]), alike[i, j] > 0 ? alike[i, j] + best[i + 1, j + 1] : 0);
                }
            for (int i = 0, j = 0; i < n && j < m;)
                if (alike[i, j] > 0 && best[i, j] == alike[i, j] + best[i + 1, j + 1]) { yield return (a[start + i], b[start + j]); i++; j++; }
                else if (best[i, j] == best[i + 1, j]) i++;
                else j++;
        }

        float Alike(SyntaxNode a, SyntaxNode b, bool only, bool sameOnly)
        {
            if (Text(a) == Text(b)) return 2;
            if (NameOf(a) is { } name) return name == NameOf(b) ? 1 : 0;   // a variable is its name
            if (sameOnly) return 0;
            if (only) return 1;
            var words = Text(a).Split('\n', 200).ToLookup(w => w);
            var other = Text(b).Split('\n', 200).ToLookup(w => w);
            int shared = words.Sum(w => Math.Min(w.Count(), other[w.Key].Count()));
            float share = 2f * shared / (words.Sum(w => w.Count()) + other.Sum(w => w.Count()));
            return share >= 0.35f ? share : 0;
        }

        static string NameOf(SyntaxNode n) => n switch
        {
            VariableDeclaratorSyntax v => v.Identifier.Text,
            SingleVariableDesignationSyntax v => v.Identifier.Text,
            ParameterSyntax p => p.Identifier.Text,
            LocalFunctionStatementSyntax f => f.Identifier.Text,
            _ => null,
        };

        string Text(SyntaxNode n) => texts.TryGetValue(n, out var t) ? t : texts[n] = string.Join('\n', n.DescendantTokens().Select(x => x.Text));

        // ------------------------------------------------------------------ what a lambda is

        static IMethodSymbol MethodOf(SemanticModel model, SyntaxNode lambda) =>
            (lambda is LocalFunctionStatementSyntax ? model.GetDeclaredSymbol(lambda) : model.GetSymbolInfo(lambda).Symbol) as IMethodSymbol;

        static string Signature(SemanticModel model, SyntaxNode lambda) => MethodOf(model, lambda) is not { } m ? null
            : $"{m.RefKind} {m.ReturnType.ToDisplayString()} {m.Arity} {m.IsAsync} {m.IsStatic}({string.Join(", ", m.Parameters.Select(p => $"{p.RefKind} {p.Type.ToDisplayString()}"))})";

        static string TypeOf(ISymbol s) => s switch
        {
            ILocalSymbol v => v.Type.ToDisplayString(),
            IParameterSymbol p => p.Type.ToDisplayString(),
            _ => "",
        };

        /// <summary>Whether a callback made by the old code misses something the new code reads. What it holds is found by name, type and the block it is declared in.</summary>
        bool HoldsOthers(SyntaxNode o, SyntaxNode n)
        {
            var a = Captures(oldModel, o);
            var b = Captures(newModel, n);
            return a.Count != b.Count || b.Any(v => !a.TryGetValue(v.Key, out var was) || was.Type != v.Value.Type
                || (v.Value.In == null ? was.In != null : oldOf.GetValueOrDefault(v.Value.In) != was.In));
        }

        // The compiler keeps the variables of one block together.
        static SyntaxNode BlockOf(SyntaxNode declared) => declared.Ancestors().FirstOrDefault(n => n is BlockSyntax or ForStatementSyntax or CommonForEachStatementSyntax
            or UsingStatementSyntax or FixedStatementSyntax or CatchClauseSyntax or SwitchSectionSyntax or SwitchExpressionArmSyntax or MemberDeclarationSyntax or AccessorDeclarationSyntax || IsLambda(n));

        /// <summary>The outside variables a lambda holds on to, "this" included.</summary>
        static Dictionary<string, (string Type, SyntaxNode In)> Captures(SemanticModel model, SyntaxNode lambda)
        {
            var found = new Dictionary<string, (string, SyntaxNode)>();
            foreach (var n in lambda.DescendantNodes())
            {
                if (n is ThisExpressionSyntax or BaseExpressionSyntax) found["this"] = ("", null);
                if (n is not SimpleNameSyntax name) continue;
                switch (model.GetSymbolInfo(name).Symbol)
                {
                    case ILocalSymbol { IsConst: false } or IParameterSymbol when model.GetSymbolInfo(name).Symbol is var s
                        && s.DeclaringSyntaxReferences.FirstOrDefault() is { } at && !(at.SyntaxTree == lambda.SyntaxTree && lambda.Span.Contains(at.Span)):
                        var block = at.GetSyntax() is var declared && declared is CommonForEachStatementSyntax ? declared : BlockOf(declared);
                        // Not a node the map is asked about; the whole member is always paired with itself.
                        found[s.Name] = (TypeOf(s), block is AccessorDeclarationSyntax or MemberDeclarationSyntax ? null : block);
                        break;
                    case { IsStatic: false } member and (IFieldSymbol or IPropertySymbol or IEventSymbol or IMethodSymbol { MethodKind: not MethodKind.LocalFunction }) when Unqualified(name):
                        found["this"] = ("", null);
                        break;
                }
            }
            return found;
        }

        static bool Unqualified(SimpleNameSyntax n) => n.Parent switch
        {
            MemberAccessExpressionSyntax a => a.Expression == n,
            MemberBindingExpressionSyntax or QualifiedNameSyntax or NameColonSyntax or NameEqualsSyntax => false,
            AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax } a => a.Left != n,
            _ => true,
        };

        // ------------------------------------------------------------------ callbacks the game may still hold

        void Lose(SyntaxNode lambda, string how)
        {
            lost++;
            if (Held(lambda))
                broken.Add(lambda is LocalFunctionStatementSyntax f ? $"the callback {f.Identifier.Text} {how}" : $"the callback made at line {Line(lambda)} {how}");
            // What it made while it ran can outlive it: a timer started for each block of a list.
            foreach (var inner in lambda.DescendantNodes(n => n == lambda || !IsLambda(n)).Where(n => n != lambda && IsLambda(n))) Lose(inner, how);
        }

        void LoseQuery(QueryExpressionSyntax query, string how)
        {
            // The compiler makes a callback for each part. It is enough to know that some of them end.
            lost += query.DescendantNodes().Count(n => IsQueryPart(n)) * 2;
            if (!ReadAtOnce(query)) broken.Add($"the query made at line {Line(query)} {how}");
        }

        static int Line(SyntaxNode n) => n.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

        /// <summary>Whether something may call a lambda after the statement that made it: a timer, an event, a dialog.</summary>
        bool Held(SyntaxNode lambda)
        {
            if (lambda is LocalFunctionStatementSyntax)
            {
                var symbol = oldModel.GetDeclaredSymbol(lambda);
                var scope = lambda.Ancestors().FirstOrDefault(n => n is MemberDeclarationSyntax);
                return scope == null || scope.DescendantNodes().OfType<IdentifierNameSyntax>().Any(n => n.Identifier.Text == symbol?.Name
                    && n.Parent is not InvocationExpressionSyntax && SymbolEqualityComparer.Default.Equals(oldModel.GetSymbolInfo(n).Symbol?.OriginalDefinition, symbol));
            }
            var at = lambda.Parent;
            while (at is ParenthesizedExpressionSyntax or CastExpressionSyntax) at = at.Parent;
            return !(at is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax call } given && UsedUp(call) && AsksForCode(call, given));
        }

        // List.ForEach asks for code to run. List.Add takes a callback as it would take any other thing, and keeps it.
        bool AsksForCode(InvocationExpressionSyntax call, ArgumentSyntax given)
        {
            var all = ((IMethodSymbol)oldModel.GetSymbolInfo(call).Symbol).OriginalDefinition.Parameters;
            int at = given.NameColon is { } named ? all.IndexOf(all.FirstOrDefault(p => p.Name == named.Name.Identifier.Text)) : Math.Min(call.ArgumentList.Arguments.IndexOf(given), all.Length - 1);
            return at >= 0 && all[at].Type.TypeKind == TypeKind.Delegate;
        }

        /// <summary>Whether this call is done with what it was given once the statement it is in is done.</summary>
        bool UsedUp(InvocationExpressionSyntax call) =>
            oldModel.GetSymbolInfo(call).Symbol is IMethodSymbol method && UsesAtOnce(method) && (!IsLazy(method.ReturnType) || ReadAtOnce(call));

        /// <summary>Whether a sequence that is made while it is read (Where, Select) is read right here, and not kept.</summary>
        bool ReadAtOnce(ExpressionSyntax sequence)
        {
            var at = sequence.Parent;
            while (at is ParenthesizedExpressionSyntax or CastExpressionSyntax) at = at.Parent;
            return at switch
            {
                MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax next } => UsedUp(next),
                ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax call } => UsedUp(call)
                    || oldModel.GetSymbolInfo(call).Symbol is IMethodSymbol { ContainingType.SpecialType: SpecialType.System_String },
                ArgumentSyntax { Parent.Parent: BaseObjectCreationExpressionSyntax made } =>
                    oldModel.GetTypeInfo(made).Type is { } type && type.ToDisplayString().StartsWith("System.Collections.", StringComparison.Ordinal),
                SpreadElementSyntax => true,
                CommonForEachStatementSyntax each => !each.Ancestors().TakeWhile(n => n is not MemberDeclarationSyntax).Append(each)
                    .Any(n => n.DescendantNodes(d => d == n || !IsLambda(d)).Any(IsSuspension)),
                FromClauseSyntax or JoinClauseSyntax when at.FirstAncestorOrSelf<QueryExpressionSyntax>() is { } query => ReadAtOnce(query),
                _ => false,
            };
        }

        static bool IsLazy(ITypeSymbol type) => type.TypeKind == TypeKind.Interface
            && (type.ToDisplayString().StartsWith("System.Collections.Generic.I", StringComparison.Ordinal) || type.ToDisplayString().StartsWith("System.Linq.I", StringComparison.Ordinal)
                || type.SpecialType == SpecialType.System_Collections_IEnumerable);

        // Methods that are done with a lambda when they return, or when their result has been read.
        static readonly string[] AtOnceTypes = { "System.Linq.", "System.Collections.", "System.Array.", "System.MemoryExtensions." };
        static readonly string[] AtOnceEngine = { "Get", "Walk", "Search", "Find", "RayTrace", "Any", "Is", "Has", "Count", "ForEach", "Remove" };

        static bool UsesAtOnce(IMethodSymbol m)
        {
            var type = m.ContainingType?.OriginalDefinition.ToDisplayString() + ".";
            if (m.Name == "Create") return false;   // a comparer keeps it
            return AtOnceTypes.Any(t => type.StartsWith(t, StringComparison.Ordinal))
                || type.StartsWith("Vintagestory.", StringComparison.Ordinal) && AtOnceEngine.Any(p => m.Name.StartsWith(p, StringComparison.Ordinal));
        }
    }
}
