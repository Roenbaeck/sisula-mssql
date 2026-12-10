using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Data.SqlTypes;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.Server;

// Partial so that tests/SqlJsonEmulation.cs can supply the JSON access in a test build, which
// defines SISULA_TEST. A normal build is a single file and behaves exactly as before.
public static partial class SisulaRenderer
{
    // Precompiled directive regexes (caching for performance)
    private static readonly Regex ReForeach = new Regex("^\\s*\\$/\\s*foreach\\s+(\\w+)\\s+in\\s+(.+?)\\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReForeachInline = new Regex("^\\s*\\$/\\s*foreach\\s+(\\w+)\\s+in\\s+(.+?)\\s+(.*?)\\$/\\s*endfor\\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReForeachInlineEmbedded = new Regex("\\$/\\s*foreach\\s+(\\w+)\\s+in\\s+(.+?)\\s+(.*?)\\$/\\s*endfor", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReEndFor = new Regex("^\\s*\\$/\\s*endfor\\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReIfInline = new Regex("^\\s*\\$/\\s*if\\s+(.*?)\\s*\\$/\\s*endif\\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex ReIfInlineEmbedded = new Regex("\\$/\\s*if\\s+(.*?)\\$/\\s*endif\\s*", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex ReIf = new Regex("^\\s*\\$/\\s*if\\s+(.+?)\\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReEndIf = new Regex("^\\s*\\$/\\s*endif\\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReElse = new Regex("^\\s*\\$/\\s*else\\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReElif = new Regex("^\\s*\\$/\\s*elif\\s+(.+?)\\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // A line guard, "<content> $/ when <condition>": the content (without the spaces before the guard) and the condition.
    private static readonly Regex ReWhen = new Regex("^(.*?)[ \\t]*\\$/[ \\t]*when\\b(.*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex ReHasWhen = new Regex("\\$/\\s*when\\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReCommentLine = new Regex("^\\s*\\$-.*$", RegexOptions.Compiled);
    private static readonly Regex ReInlineComment = new Regex("\\$-.*?-\\$", RegexOptions.Compiled);
    // Negation of one term: "not x" or "!x". Binds tighter than and/or; "!=" is a comparison, not a negation.
    private static readonly Regex ReNot = new Regex("^(?:not\\s+|!(?!=)\\s*)(.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.Singleline);
    // A complete inline if or foreach closes on its own line, so it does not open a block.
    private static readonly Regex ReAnyEndIf = new Regex("\\$/\\s*endif", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReAnyEndFor = new Regex("\\$/\\s*endfor", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // An empty array as JSON_QUERY returns it: the original text, so the brackets may hold whitespace.
    private static readonly Regex ReEmptyArray = new Regex("^\\[\\s*\\]$", RegexOptions.Compiled);
    // The three token forms in one pattern, so that a single pass renders them:
    //   $'path'$           a quoted SQL string literal
    //   $|path|$           text that is safe on one SQL comment line
    //   $path$ or ${path}$ the value as it is
    private const string TokenPath = "[\\p{L}\\p{Nd}_]+(?:\\[\\d+\\])?(?:\\.[\\p{L}\\p{Nd}_]+(?:\\[\\d+\\])?)*(?:\\(\\))?";
    private static readonly Regex ReToken = new Regex(
        "\\$'(" + TokenPath + ")'\\$" + "|\\$\\|(" + TokenPath + ")\\|\\$" + "|\\$\\{?(" + TokenPath + ")\\}?\\$",
        RegexOptions.Compiled | RegexOptions.Singleline);

    [SqlFunction(DataAccess = DataAccessKind.Read, SystemDataAccess = SystemDataAccessKind.Read, IsDeterministic = false, IsPrecise = true)]
    public static SqlString fn_sisulate(SqlString template, SqlString bindingsJson)
    {
        if (template.IsNull) return SqlString.Null;
        var ctxJson = bindingsJson.IsNull ? string.Empty : bindingsJson.Value ?? string.Empty;
        return new SqlString(Render(template.Value, ctxJson));
    }

    // Split outer SQL and /*~ ... ~*/ blocks
    private static string Render(string tpl, string ctxJson)
    {
        // If no explicit blocks are present, treat the whole template as a Sisula script
        if (tpl == null) return string.Empty;
        if (tpl.IndexOf("/*~", StringComparison.Ordinal) < 0)
        {
            return RenderScript(tpl, ctxJson, null);
        }
        return Render(tpl, ctxJson, null);
    }

    // Overload that carries loop variables to support nested foreach
    private static string Render(string tpl, string ctxJson, Dictionary<string, string> loopVars)
    {
        if (string.IsNullOrEmpty(tpl)) return string.Empty;
        var sb = new StringBuilder();
        int i = 0;
        while (i < tpl.Length)
        {
            int open = tpl.IndexOf("/*~", i, StringComparison.Ordinal);
            if (open < 0)
            {
                // No more blocks; append rest as literal
                sb.Append(tpl, i, tpl.Length - i);
                break;
            }
            // Append literal text before the block
            if (open > i) sb.Append(tpl, i, open - i);

            // Find matching close with nesting awareness
            int pos = open + 3; // after '/*~'
            int depth = 1;
            while (pos < tpl.Length && depth > 0)
            {
                int nextOpen = tpl.IndexOf("/*~", pos, StringComparison.Ordinal);
                int nextClose = tpl.IndexOf("~*/", pos, StringComparison.Ordinal);
                if (nextClose < 0)
                {
                    // Unbalanced; treat remainder as literal
                    sb.Append(tpl, open, tpl.Length - open);
                    i = tpl.Length;
                    goto ContinueOuter;
                }
                if (nextOpen >= 0 && nextOpen < nextClose)
                {
                    depth++;
                    pos = nextOpen + 3;
                }
                else
                {
                    depth--;
                    pos = nextClose + 3;
                }
            }
            int close = pos - 3; // position of '~*/'
            if (depth == 0)
            {
                var blockContent = tpl.Substring(open + 3, close - (open + 3));
                sb.Append(RenderBlock(blockContent, ctxJson, loopVars));
                i = close + 3;
            }
            else
            {
                // Unbalanced; append rest and stop
                sb.Append(tpl, open, tpl.Length - open);
                i = tpl.Length;
            }

        ContinueOuter:;
        }
        return sb.ToString();
    }

    // A line opens a block only when the directive is alone on it. "$/ if c A $/ endif" and
    // "$/ foreach x in xs A $/ endfor" close on the same line, so they are inline and must not
    // change the nesting depth while a block's body is being scanned for its end.
    private static bool OpensBlockIf(string line)
    {
        return ReIf.IsMatch(line) && !ReAnyEndIf.IsMatch(line);
    }

    private static bool OpensBlockForeach(string line)
    {
        return ReForeach.IsMatch(line) && !ReAnyEndFor.IsMatch(line);
    }

    private static string RenderBlock(string block, string ctxJson, Dictionary<string, string> loopVars)
    {
        return RenderScript(block, ctxJson, loopVars);
    }

    // Parse a simple line-based script with directives (supports optional "$/" prefix):
    //   foreach <var> in <path>
    //   end
    // Other lines are treated as content and expanded inline.
    private static string RenderScript(string text, string ctxJson, Dictionary<string, string> loopVars)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        // Precompiled regexes handle directive matching (Require $/ prefix for all directives)
    var reForeach = ReForeach;
    var reForeachInline = ReForeachInline;
    var reForeachInlineEmbedded = ReForeachInlineEmbedded;
    var reEndFor = ReEndFor;
    var reIfInline = ReIfInline;
    var reIfInlineEmbedded = ReIfInlineEmbedded;
    var reIf = ReIf;
    var reEndIf = ReEndIf; // For future if-blocks
    var reElse = ReElse;
    var reCommentLine = ReCommentLine;
    var reInlineComment = ReInlineComment;

        var sb = new StringBuilder();
        int pos = 0;

        while (pos < text.Length)
        {
            int lineEnd = text.IndexOf('\n', pos);
            bool hasNewline = lineEnd >= 0;
            int lineStop = hasNewline ? lineEnd : text.Length;
            // Handle CRLF
            int lineStopTrim = lineStop;
            if (lineStopTrim > pos && text[lineStopTrim - 1] == '\r') lineStopTrim--;
            var line = text.Substring(pos, lineStopTrim - pos);

            if (reCommentLine.IsMatch(line))
            {
                pos = hasNewline ? (lineEnd + 1) : text.Length;
                continue;
            }

            line = reInlineComment.Replace(line, string.Empty);

            // A line guard keeps its line, without the guard, when the condition holds, and leaves it out, newline and all,
            // when it does not.
            if (ReHasWhen.IsMatch(line))
            {
                string guardContent, guardCondition;
                SplitLineGuard(line, out guardContent, out guardCondition);
                if (!EvalConditionInContext(guardCondition, ctxJson, loopVars))
                {
                    pos = hasNewline ? (lineEnd + 1) : text.Length;
                    continue;
                }
                line = guardContent;
            }

            var mForInline = reForeachInline.Match(line);
            if (mForInline.Success)
            {
                pos = hasNewline ? (lineEnd + 1) : text.Length;
                var rendered = RenderInlineForeachMatch(mForInline, ctxJson, loopVars, reForeachInlineEmbedded, reIfInlineEmbedded);
                sb.Append(rendered);
                if (hasNewline) sb.Append('\n');
                continue;
            }

            var mFor = reForeach.Match(line);
            if (mFor.Success)
            {
                // Capture body until matching endfor (only $/ endfor closes foreach)
                pos = hasNewline ? (lineEnd + 1) : text.Length;
                var bodyStart = pos;
                int depth = 1;
                while (pos < text.Length && depth > 0)
                {
                    int nextLineEnd = text.IndexOf('\n', pos);
                    bool nl = nextLineEnd >= 0;
                    int stop = nl ? nextLineEnd : text.Length;
                    int stopTrim = stop;
                    if (stopTrim > pos && text[stopTrim - 1] == '\r') stopTrim--;
                    var innerLine = text.Substring(pos, stopTrim - pos);

                    if (OpensBlockForeach(innerLine)) depth++;
                    else if (reEndFor.IsMatch(innerLine)) { depth--; if (depth == 0) { pos = nl ? (nextLineEnd + 1) : text.Length; break; } }
                    // $/ endif does NOT close foreach

                    if (depth > 0)
                    {
                        pos = nl ? (nextLineEnd + 1) : text.Length;
                    }
                }
                var body = text.Substring(bodyStart, Math.Max(0, pos - bodyStart - 0));

                var varName = mFor.Groups[1].Value;
                var spec = mFor.Groups[2].Value.Trim();
                string path, whereExpr, orderPath; bool orderDesc;
                ParseForeachSpec(spec, out path, out whereExpr, out orderPath, out orderDesc);

                var items = PrepareForeachItems(ctxJson, loopVars, path, whereExpr, orderPath, orderDesc, varName);

                int n = items.Count;
                for (int i = 0; i < n; i++)
                {
                    var itemJson = items[i];
                    var childVars = loopVars != null
                        ? new Dictionary<string, string>(loopVars)
                        : new Dictionary<string, string>();
                    childVars[varName] = itemJson;
                    // Add per-variable loop metadata (no global LOOP). Key: __LOOP__<varName>
                    var loopJson = string.Format("{{\"index\":{0},\"count\":{1},\"first\":{2},\"last\":{3}}}",
                        i, n, (i == 0 ? "true" : "false"), (i == n - 1 ? "true" : "false"));
                    childVars["__LOOP__" + varName] = loopJson;
                    sb.Append(RenderScript(body, ctxJson, childVars));
                }
                continue;
            }

            // If this line is a standalone endfor (at top level), swallow it
            if (reEndFor.IsMatch(line))
            {
                pos = hasNewline ? (lineEnd + 1) : text.Length;
                continue;
            }
            // If this line is a standalone endif (at top level), swallow it (future if-blocks)
            if (reEndIf.IsMatch(line))
            {
                pos = hasNewline ? (lineEnd + 1) : text.Length;
                continue;
            }

            // Expand inline directives on content lines BEFORE checking block directives. This keeps an
            // inline "$/ if ... $/ endif" from being mistaken for a block-level if, and keeps the
            // indentation of a line that holds nothing else.
            if (reForeachInlineEmbedded.IsMatch(line))
            {
                line = ExpandInlineForeach(line, ctxJson, loopVars, reForeachInlineEmbedded, reIfInlineEmbedded);
            }
            if (reIfInlineEmbedded.IsMatch(line))
            {
                line = ExpandInlineIfs(line, ctxJson, loopVars, reIfInlineEmbedded);
            }

            // Whatever inline if is left: $/ if <cond> <content> $/ endif
            var mIfInline = reIfInline.Match(line);
            if (mIfInline.Success)
            {
                string condition, whenTrue, whenFalse;
                SplitInlineIfBody(mIfInline.Groups[1].Value, out condition, out whenTrue, out whenFalse);
                bool condResult = EvalConditionInContext(condition, ctxJson, loopVars);
                var branch = condResult ? whenTrue : whenFalse;
                if (!string.IsNullOrEmpty(branch))
                {
                    sb.Append(RenderInline(branch, ctxJson, loopVars));
                }
                if (hasNewline) sb.Append('\n');
                pos = hasNewline ? (lineEnd + 1) : text.Length;
                continue;
            }

            var mIf = reIf.Match(line);
            if (mIf.Success)
            {
                // Capture body until matching endif (only $/ endif closes if)
                pos = hasNewline ? (lineEnd + 1) : text.Length;
                var bodyStart = pos;
                int depth = 1;
                bool elseFound = false;
                int trueBodyEnd = -1;
                int elseBodyStart = -1;
                int endIfStart = -1;
                var elifConditions = new List<string>();
                var elifStarts = new List<int>();
                var elifEnds = new List<int>();
                while (pos < text.Length && depth > 0)
                {
                    int nextLineEnd = text.IndexOf('\n', pos);
                    bool nl = nextLineEnd >= 0;
                    int stop = nl ? nextLineEnd : text.Length;
                    int stopTrim = stop;
                    if (stopTrim > pos && text[stopTrim - 1] == '\r') stopTrim--;
                    var innerLine = text.Substring(pos, stopTrim - pos);

                    if (OpensBlockIf(innerLine)) depth++;
                    else if (depth == 1 && ReElif.IsMatch(innerLine))
                    {
                        if (elseFound) throw new ArgumentException("Sisula: \"$/ elif\" after \"$/ else\": " + innerLine.Trim());
                        if (elifConditions.Count > 0) elifEnds[elifEnds.Count - 1] = pos;
                        else trueBodyEnd = pos;
                        var elifCondition = ReElif.Match(innerLine).Groups[1].Value.Trim();
                        pos = nl ? (nextLineEnd + 1) : text.Length;
                        elifConditions.Add(elifCondition);
                        elifStarts.Add(pos);
                        elifEnds.Add(-1);
                        continue;
                    }
                    else if (depth == 1 && reElse.IsMatch(innerLine))
                    {
                        elseFound = true;
                        if (elifConditions.Count == 0) trueBodyEnd = pos;
                        else if (elifEnds[elifEnds.Count - 1] < 0) elifEnds[elifEnds.Count - 1] = pos;
                        pos = nl ? (nextLineEnd + 1) : text.Length;
                        elseBodyStart = pos;
                        continue;
                    }
                    else if (reEndIf.IsMatch(innerLine))
                    {
                        depth--;
                        if (depth == 0)
                        {
                            endIfStart = pos;
                            pos = nl ? (nextLineEnd + 1) : text.Length;
                            break;
                        }
                    }
                    // $/ endfor does NOT close if

                    if (depth > 0)
                    {
                        pos = nl ? (nextLineEnd + 1) : text.Length;
                    }
                }
                if (endIfStart < 0) endIfStart = pos;
                if (elifEnds.Count > 0 && elifEnds[elifEnds.Count - 1] < 0) elifEnds[elifEnds.Count - 1] = endIfStart;
                if (!elseFound && elifConditions.Count == 0) trueBodyEnd = endIfStart;
                else if (trueBodyEnd < 0) trueBodyEnd = endIfStart;

                var trueBody = text.Substring(bodyStart, Math.Max(0, trueBodyEnd - bodyStart));
                var elseBody = string.Empty;
                if (elseFound && elseBodyStart >= 0)
                {
                    elseBody = text.Substring(elseBodyStart, Math.Max(0, endIfStart - elseBodyStart));
                }

                // The conditions are tested in order, and the first that holds decides (loop variables are in scope)
                var condition = mIf.Groups[1].Value.Trim();
                string branchBody = null;
                if (EvalConditionInContext(condition, ctxJson, loopVars)) branchBody = trueBody;
                for (int e = 0; branchBody == null && e < elifConditions.Count; e++)
                {
                    if (EvalConditionInContext(elifConditions[e], ctxJson, loopVars))
                        branchBody = text.Substring(elifStarts[e], Math.Max(0, elifEnds[e] - elifStarts[e]));
                }
                if (branchBody == null) branchBody = elseBody;
                if (!string.IsNullOrEmpty(branchBody))
                {
                    sb.Append(RenderScript(branchBody, ctxJson, loopVars));
                }
                continue;
            }

            // Content line: expand tokens inline and preserve newline
            // If line became empty after removing inline comments, skip emitting content but keep newline if present
            if (line.Trim().Length > 0)
            {
                sb.Append(RenderInline(line, ctxJson, loopVars));
            }
            if (hasNewline) sb.Append('\n');
            pos = hasNewline ? (lineEnd + 1) : text.Length;
        }

        return sb.ToString();
    }

    private static void ParseForeachSpec(string spec, out string path, out string whereExpr, out string orderPath, out bool orderDesc)
    {
        whereExpr = null; orderPath = null; orderDesc = false; path = spec;
        if (string.IsNullOrEmpty(spec)) { path = string.Empty; return; }
        // Find ORDER BY (last occurrence) and WHERE (before it)
        var specLower = spec.ToLowerInvariant();
        int obIdx = specLower.LastIndexOf(" order by ", StringComparison.Ordinal);
        string left = spec; string right = null;
        if (obIdx >= 0)
        {
            left = spec.Substring(0, obIdx).TrimEnd();
            right = spec.Substring(obIdx + 10).Trim(); // after ' order by '
            if (!string.IsNullOrEmpty(right))
            {
                var parts = right.Split(new char[] {' '}, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0)
                {
                    orderPath = parts[0];
                    if (parts.Length > 1) { orderDesc = parts[1].Equals("desc", StringComparison.OrdinalIgnoreCase); }
                }
            }
        }
        int wIdx = left.ToLowerInvariant().LastIndexOf(" where ", StringComparison.Ordinal);
        if (wIdx >= 0)
        {
            path = left.Substring(0, wIdx).TrimEnd();
            whereExpr = left.Substring(wIdx + 7).Trim(); // after ' where '
        }
        else
        {
            path = left.Trim();
        }
    }

    private static List<string> PrepareForeachItems(string ctxJson, Dictionary<string, string> loopVars,
        string path, string whereExpr, string orderPath, bool orderDesc, string varName)
    {
        var items = new List<string>(EnumerateJsonArray(ctxJson, path, loopVars));
        if (!string.IsNullOrEmpty(whereExpr))
        {
            var filtered = new List<string>(items.Count);
            foreach (var it in items)
            {
                if (EvalConditionOnItem(it, varName, whereExpr, loopVars)) filtered.Add(it);
            }
            items = filtered;
        }
        if (!string.IsNullOrEmpty(orderPath))
        {
            items.Sort((a, b) =>
            {
                var ka = GetOrderKey(a, varName, orderPath);
                var kb = GetOrderKey(b, varName, orderPath);
                int cmp;
                double da, db;
                if (ka == null && kb == null) cmp = 0;
                else if (ka == null) cmp = 1;
                else if (kb == null) cmp = -1;
                else if (TryParseDoubleInvariant(ka, out da) && TryParseDoubleInvariant(kb, out db)) cmp = da.CompareTo(db);
                else cmp = string.Compare(ka, kb, StringComparison.OrdinalIgnoreCase);
                return orderDesc ? -cmp : cmp;
            });
        }
        return items;
    }

    // Reusable: evaluate a simple boolean expression on an item (for foreach where; later for if)
    private static bool EvalConditionOnItem(string itemJson, string varName, string expr, Dictionary<string, string> loopVars)
    {
        if (string.IsNullOrWhiteSpace(expr)) return true;
        expr = expr.Trim();

        // Handle "or" operator (lowest precedence)
        var orParts = SplitByLogicalOperator(expr, "or");
        if (orParts.Count > 1)
        {
            foreach (var part in orParts)
            {
                if (EvalConditionOnItem(itemJson, varName, part.Trim(), loopVars))
                    return true;
            }
            return false;
        }

        // Handle "and" operator (higher precedence)
        var andParts = SplitByLogicalOperator(expr, "and");
        if (andParts.Count > 1)
        {
            foreach (var part in andParts)
            {
                if (!EvalConditionOnItem(itemJson, varName, part.Trim(), loopVars))
                    return false;
            }
            return true;
        }

        // Negation of the single term that follows: "not x" or "!x"
        var mNotItem = ReNot.Match(expr);
        if (mNotItem.Success) return !EvalConditionOnItem(itemJson, varName, mNotItem.Groups[1].Value.Trim(), loopVars);

        // Function call: contains(x,'y'), startswith(x,'y'), endswith(x,'y')
        var mFunc = Regex.Match(expr, @"^(\w+)\s*\((.*)\)$", RegexOptions.Singleline);
        if (mFunc.Success)
        {
            var fname = mFunc.Groups[1].Value.ToLowerInvariant();
            var argSpan = mFunc.Groups[2].Value;
            var args = SplitArgs(argSpan);
            if (args.Length >= 2)
            {
                var left = ResolveOperand(args[0], itemJson, varName, loopVars);
                var right = ResolveOperand(args[1], itemJson, varName, loopVars);
                var ls = ToStringOrNull(left);
                var rs = ToStringOrNull(right);
                if (ls == null || rs == null) return false;
                switch (fname)
                {
                    case "contains": return ls.IndexOf(rs, StringComparison.OrdinalIgnoreCase) >= 0;
                    case "startswith": return ls.StartsWith(rs, StringComparison.OrdinalIgnoreCase);
                    case "endswith": return ls.EndsWith(rs, StringComparison.OrdinalIgnoreCase);
                }
            }
            return false;
        }

        // Comparison operators: ==, !=, >=, <=, >, <
        string op = null; int idx = -1;
        foreach (var cand in new[] {"==","!=",">=","<=","=",">","<"})
        {
            idx = IndexOfOp(expr, cand);
            if (idx >= 0) { op = cand; break; }
        }
        if (op != null)
        {
            var left = expr.Substring(0, idx).Trim();
            var right = expr.Substring(idx + op.Length).Trim();
            var lv = ResolveOperand(left, itemJson, varName, loopVars);
            var rv = ResolveOperand(right, itemJson, varName, loopVars);
            return CompareOperands(lv, rv, op == "=" ? "==" : op);
        }

        // Only a single path is left at this point. Anything with whitespace outside a literal is an
        // expression this renderer does not understand; failing loudly beats silently evaluating false.
        if (expr.IndexOf('"') < 0 && ContainsWhitespace(expr))
            throw new ArgumentException("Sisula: cannot parse condition: " + expr);

        // Fallback: truthy check on metadata or path (relative to varName)
        var metaCheck = TryResolveLoopMetadata(loopVars, expr, varName);
        if (metaCheck != null) return Truthy(metaCheck);

        var val = ResolvePathValue(expr, itemJson, varName);
        return Truthy(val);
    }

    // Evaluate a condition expression with access to global ctxJson and loopVars (for LOOP.first, etc.)
    private static bool EvalConditionInContext(string expr, string ctxJson, Dictionary<string, string> loopVars)
    {
        if (string.IsNullOrWhiteSpace(expr)) return true;
        expr = expr.Trim();

        // Handle "or" operator (lowest precedence)
        var orParts = SplitByLogicalOperator(expr, "or");
        if (orParts.Count > 1)
        {
            foreach (var part in orParts)
            {
                if (EvalConditionInContext(part.Trim(), ctxJson, loopVars))
                    return true;
            }
            return false;
        }

        // Handle "and" operator (higher precedence)
        var andParts = SplitByLogicalOperator(expr, "and");
        if (andParts.Count > 1)
        {
            foreach (var part in andParts)
            {
                if (!EvalConditionInContext(part.Trim(), ctxJson, loopVars))
                    return false;
            }
            return true;
        }

        // Negation of the single term that follows: "not x" or "!x"
        var mNotCtx = ReNot.Match(expr);
        if (mNotCtx.Success) return !EvalConditionInContext(mNotCtx.Groups[1].Value.Trim(), ctxJson, loopVars);

        // If expression references LOOP or another loop var, and loopVars contains it, resolve accordingly.
        // We'll delegate to EvalConditionOnItem by passing the matched itemJson and varName when appropriate.

        // Check for function calls - these need special handling to detect loop variable references in args
        var mFuncCheck = Regex.Match(expr, @"^(\w+)\s*\((.*)\)$", RegexOptions.Singleline);
        if (mFuncCheck.Success)
        {
            // Extract function arguments to check if they reference loop variables
            var argSpan = mFuncCheck.Groups[2].Value;
            // Simple heuristic: if args contain "varName.", treat as loop variable context
            if (loopVars != null)
            {
                foreach (var kvp in loopVars)
                {
                    if (kvp.Key.StartsWith("__LOOP__", StringComparison.Ordinal)) continue;
                    var varName = kvp.Key;
                    // Check if function args reference this loop variable
                    if (argSpan.Contains(varName + ".") || argSpan.Contains(varName + ",") || argSpan.Contains(varName + ")") || argSpan.StartsWith(varName))
                    {
                        // Function references this loop variable - evaluate in that context
                        return EvalConditionOnItem(kvp.Value, varName, expr, loopVars);
                    }
                }
            }
            // No loop variable reference found - evaluate against global context
            return EvalConditionOnItem(ctxJson, string.Empty, expr, loopVars);
        }

        // Simple heuristic: if expr contains an identifier followed by a dot (like LOOP.first),
        // treat the left-most identifier as varName and evaluate against its JSON.
        // Handle method-style metadata: varName.first(), varName.last(), varName.index(), varName.count()
        var mMethod = Regex.Match(expr, "^(\\w+)\\.(first|last|index|count)\\s*\\(\\s*\\)\\s*$", RegexOptions.IgnoreCase);
        if (mMethod.Success)
        {
            var varName = mMethod.Groups[1].Value;
            var method = mMethod.Groups[2].Value.ToLowerInvariant();
            if (loopVars != null && loopVars.ContainsKey("__LOOP__" + varName))
            {
                var meta = loopVars["__LOOP__" + varName];
                switch (method)
                {
                    case "first": return string.Equals(JsonRead(meta, "$.first"), "true", StringComparison.OrdinalIgnoreCase);
                    case "last": return string.Equals(JsonRead(meta, "$.last"), "true", StringComparison.OrdinalIgnoreCase);
                    case "index":
                        double idx; return TryParseDoubleInvariant(JsonRead(meta, "$.index"), out idx) && idx != 0; // non-zero truthiness for index when used in boolean context
                    case "count":
                        double cnt; return TryParseDoubleInvariant(JsonRead(meta, "$.count"), out cnt) && cnt != 0;
                }
            }
            return false;
        }

        // NOTE: property-style access (varName.first) is NOT supported for loop metadata to avoid ambiguity.
        // Only the method form varName.first() / varName.index() / varName.count() / varName.last() is supported.

        // Fallback to original varName.property handling (treat as regular path on the item/global context)
        var m = Regex.Match(expr, "^(\\w+)\\.(.+)$");
        if (m.Success)
        {
            var varName = m.Groups[1].Value;
            var rest = m.Groups[2].Value;
            // Only treat leading identifier as loop variable if actually present (or metadata)
            bool isLoopVar = loopVars != null && (loopVars.ContainsKey(varName) || loopVars.ContainsKey("__LOOP__" + varName));
            if (isLoopVar)
            {
                string itemJson = loopVars[varName];
                return EvalConditionOnItem(itemJson, varName, rest, loopVars);
            }
            // Otherwise evaluate entire expression against global context
        }
        return EvalConditionOnItem(ctxJson, string.Empty, expr, loopVars);
    }


    private static string GetOrderKey(string itemJson, string varName, string orderPath)
    {
        if (string.IsNullOrEmpty(orderPath)) return null;
        string inner;
        if (orderPath.StartsWith(varName + ".", StringComparison.Ordinal)) inner = orderPath.Substring(varName.Length + 1);
        else if (orderPath.Equals(varName, StringComparison.Ordinal)) inner = string.Empty;
        else inner = orderPath;
    return string.IsNullOrEmpty(inner) ? JsonRead(itemJson, "$") : JsonRead(itemJson, BuildJsonPath(inner));
    }

    private static bool ContainsWhitespace(string s)
    {
        for (int i = 0; i < s.Length; i++) if (char.IsWhiteSpace(s[i])) return true;
        return false;
    }

    private static bool Truthy(string v)
    {
        if (v == null) return false;
        var s = v.Trim();
        if (s.Length == 0) return false;
        if (string.Equals(s, "false", StringComparison.OrdinalIgnoreCase)) return false;
        // Numeric zero (including formats like 0.0, 0e0) treated as false
        double num;
        if (TryParseDoubleInvariant(s, out num) && num == 0d) return false;
        if (string.Equals(s, "null", StringComparison.OrdinalIgnoreCase)) return false;
        if (ReEmptyArray.IsMatch(s)) return false; // an empty array
        return true;
    }

    // Helpers for conditions
    private static int IndexOfOp(string expr, string op)
    {
        // Find operator outside quotes. A literal is double-quoted; a single quote is tracked too,
        // so that the scan agrees with the JavaScript implementation on any input.
        bool inSingle = false, inDouble = false;
        for (int i = 0; i <= expr.Length - op.Length; i++)
        {
            var ch = expr[i];
            if (!inSingle && !inDouble && (ch == '\'' || ch == '"'))
            {
                if (ch == '\'') inSingle = true; else inDouble = true;
            }
            else if (inSingle && ch == '\'') inSingle = false;
            else if (inDouble && ch == '"') inDouble = false;
            if (!inSingle && !inDouble && string.Compare(expr, i, op, 0, op.Length, StringComparison.Ordinal) == 0) return i;
        }
        return -1;
    }

    private static string[] SplitArgs(string argList)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        bool inStr = false; char quoteChar = '\0';
        for (int i = 0; i < argList.Length; i++)
        {
            var ch = argList[i];
            if (!inStr && ch == '"')
            {
                inStr = true; quoteChar = ch; sb.Append(ch); continue;
            }
            if (inStr && ch == quoteChar)
            {
                if (i + 1 < argList.Length && argList[i + 1] == quoteChar)
                {
                    sb.Append(ch);
                    sb.Append(argList[i + 1]);
                    i++;
                    continue;
                }
                inStr = false; quoteChar = '\0'; sb.Append(ch); continue;
            }
            if (!inStr && ch == ',') { parts.Add(sb.ToString().Trim()); sb.Clear(); continue; }
            sb.Append(ch);
        }
        if (sb.Length > 0) parts.Add(sb.ToString().Trim());
        return parts.ToArray();
    }

    private static List<string> SplitByLogicalOperator(string expr, string op)
    {
        var parts = new List<string>();
        if (string.IsNullOrEmpty(expr))
        {
            parts.Add(expr);
            return parts;
        }

        bool inStr = false;
        char quoteChar = '\0';
        int lastIndex = 0;
        int i = 0;

        while (i < expr.Length)
        {
            var ch = expr[i];
            
            // Handle string literals
            if (!inStr && ch == '"')
            {
                inStr = true;
                quoteChar = ch;
                i++;
                continue;
            }
            if (inStr && ch == quoteChar)
            {
                // Check for escaped quote
                if (i + 1 < expr.Length && expr[i + 1] == quoteChar)
                {
                    i += 2; // skip escaped quote
                    continue;
                }
                inStr = false;
                quoteChar = '\0';
                i++;
                continue;
            }

            // Look for operator outside strings
            if (!inStr)
            {
                // Check if we're at a word boundary and have the operator
                bool atWordBoundary = (i == 0 || !char.IsLetterOrDigit(expr[i - 1]));
                if (atWordBoundary && i + op.Length <= expr.Length)
                {
                    var candidate = expr.Substring(i, op.Length);
                    if (string.Equals(candidate, op, StringComparison.OrdinalIgnoreCase))
                    {
                        // Check word boundary after operator
                        bool afterWordBoundary = (i + op.Length >= expr.Length || !char.IsLetterOrDigit(expr[i + op.Length]));
                        if (afterWordBoundary)
                        {
                            // Found operator - add part before it
                            parts.Add(expr.Substring(lastIndex, i - lastIndex));
                            lastIndex = i + op.Length;
                            i = lastIndex;
                            continue;
                        }
                    }
                }
            }
            i++;
        }

        // Add remaining part
        parts.Add(expr.Substring(lastIndex));

        // If no operator found, return single part
        if (parts.Count == 1 && parts[0] == expr)
        {
            return parts;
        }

        return parts;
    }

    private static object ResolveOperand(string token, string itemJson, string varName, Dictionary<string, string> loopVars)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        token = token.Trim();
        // String literal in single quotes ('' -> ')
        if (token.Length >= 2)
        {
            if (token[0] == '\'' && token[token.Length - 1] == '\'')
            {
                throw new ArgumentException("Sisula string literals must use double quotes (\"value\").");
            }
            if (token[0] == '"' && token[token.Length - 1] == '"')
            {
                var inner = token.Substring(1, token.Length - 2).Replace("\"\"", "\"");
                return inner;
            }
        }
        // true/false/null
        if (string.Equals(token, "true", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(token, "false", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(token, "null", StringComparison.OrdinalIgnoreCase)) return null;
        // number
        double d;
        if (TryParseDoubleInvariant(token, out d)) return d;
        // Otherwise: metadata or path reference
        var metaVal = TryResolveLoopMetadata(loopVars, token, varName);
        if (metaVal != null)
        {
            return ConvertLoopMetadataValue(metaVal);
        }

        // Otherwise: treat as path relative to varName
        var s = ResolvePathValue(token, itemJson, varName);
        // If path yields numeric, return double
        if (TryParseDoubleInvariant(s, out d)) return d;
        // Booleans from path
        if (string.Equals(s, "true", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(s, "false", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(s, "null", StringComparison.OrdinalIgnoreCase)) return null;
        return s;
    }

    private static string ResolvePathValue(string token, string itemJson, string varName)
    {
        if (string.IsNullOrEmpty(varName))
        {
            // Global path
            return JsonRead(itemJson, BuildJsonPath(token));
        }
        string inner;
        if (token.StartsWith(varName + ".", StringComparison.Ordinal)) inner = token.Substring(varName.Length + 1);
        else if (token.Equals(varName, StringComparison.Ordinal)) inner = string.Empty;
        else inner = token;
        // If caller passed method-style like first(), strip parentheses to treat as property when resolving against an item
        if (inner.EndsWith("()", StringComparison.Ordinal)) inner = inner.Substring(0, inner.Length - 2);
        return string.IsNullOrEmpty(inner) ? JsonRead(itemJson, "$") : JsonRead(itemJson, BuildJsonPath(inner));
    }

    private static bool CompareOperands(object lv, object rv, string op)
    {
        // Null handling
        if (lv == null || rv == null)
        {
            switch (op)
            {
                case "==": return lv == null && rv == null;
                case "!=": return !(lv == null && rv == null);
                default: return false; // ordering comparisons with null -> false
            }
        }

        // Numeric compare if both doubles
        if (lv is double && rv is double)
        {
            var ld = (double)lv;
            var rd = (double)rv;
            int c = ld.CompareTo(rd);
            switch (op)
            {
                case "==": return c == 0;
                case "!=": return c != 0;
                case ">": return c > 0;
                case ">=": return c >= 0;
                case "<": return c < 0;
                case "<=": return c <= 0;
            }
        }

        // String compare (case-insensitive)
        var ls = ToStringOrNull(lv) ?? string.Empty;
        var rs = ToStringOrNull(rv) ?? string.Empty;
        int cmp = string.Compare(ls, rs, StringComparison.OrdinalIgnoreCase);
        switch (op)
        {
            case "==": return cmp == 0;
            case "!=": return cmp != 0;
            case ">": return cmp > 0;
            case ">=": return cmp >= 0;
            case "<": return cmp < 0;
            case "<=": return cmp <= 0;
        }
        return false;
    }

    private static bool TryParseDoubleInvariant(string s, out double d)
    {
        return double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d);
    }

    private static string ToStringOrNull(object v)
    {
        if (v == null) return null;
        var ss = v as string; if (ss != null) return ss;
        if (v is bool) { var bb = (bool)v; return bb ? "true" : "false"; }
        if (v is double) { var dd = (double)v; return dd.ToString(System.Globalization.CultureInfo.InvariantCulture); }
        return v.ToString();
    }

    private static string ExpandInlineIfs(string line, string ctxJson, Dictionary<string, string> loopVars, Regex matcher)
    {
        if (string.IsNullOrEmpty(line)) return line;
        return matcher.Replace(line, m =>
        {
            string condition, whenTrue, whenFalse;
            SplitInlineIfBody(m.Groups[1].Value, out condition, out whenTrue, out whenFalse);
            var branch = EvalConditionInContext(condition, ctxJson, loopVars) ? whenTrue : whenFalse;
            // the branch of an "$/ elif" is itself an inline if, which is expanded in turn
            if (branch != null && branch.IndexOf("$/", StringComparison.Ordinal) >= 0 && matcher.IsMatch(branch))
                branch = ExpandInlineIfs(branch, ctxJson, loopVars, matcher);
            return branch ?? string.Empty;
        });
    }

    // "<content> $/ when <condition>": the content, without the guard and the spaces before it, and the condition. A guard
    // decides on a line of content: a guard without a condition, or on a directive, is an error.
    private static void SplitLineGuard(string line, out string content, out string condition)
    {
        var m = ReWhen.Match(line);
        content = m.Groups[1].Value;
        condition = m.Groups[2].Value.Trim();
        if (condition.Length == 0)
            throw new ArgumentException("Sisula: a line guard \"$/ when\" needs a condition: " + line.Trim());
        if (OpensBlockIf(content) || OpensBlockForeach(content) || ReElse.IsMatch(content) || ReElif.IsMatch(content) ||
            ReEndIf.IsMatch(content) || ReEndFor.IsMatch(content))
            throw new ArgumentException("Sisula: a line guard \"$/ when\" decides on a line of content, not on a directive: " + line.Trim());
    }

    // Split an inline-if directive into condition and branch content while preserving user spacing.
    private static void SplitInlineIfBody(string body, out string condition, out string whenTrue, out string whenFalse)
    {
        condition = string.Empty;
        whenTrue = string.Empty;
        whenFalse = string.Empty;
        if (body == null) return;

        var span = body;
        int len = span.Length;
        int i = 0;
        while (i < len && char.IsWhiteSpace(span[i])) i++;
        int start = i;
        bool inString = false; char quote = '\0';
        int parenDepth = 0;

        while (i < len)
        {
            char ch = span[i];
            if (inString)
            {
                if (ch == quote)
                {
                    if (i + 1 < len && span[i + 1] == quote)
                    {
                        i++; // skip escaped quote
                    }
                    else
                    {
                        inString = false;
                    }
                }
            }
            else
            {
                if (ch == '\'' || ch == '"')
                {
                    inString = true;
                    quote = ch;
                }
                else if (ch == '(')
                {
                    parenDepth++;
                }
                else if (ch == ')')
                {
                    if (parenDepth > 0) parenDepth--;
                }
                else if (char.IsWhiteSpace(ch) && parenDepth == 0)
                {
                    int j = i;
                    while (j < len && char.IsWhiteSpace(span[j])) j++;
                    if (j >= len) break;

                    int prev = i - 1;
                    while (prev >= start && char.IsWhiteSpace(span[prev])) prev--;
                    if (prev >= start && IsBinaryOperatorChar(span[prev]))
                    {
                        i = j;
                        continue;
                    }

                    if (StartsWithBinaryOperator(span, j) || StartsWithLogicalOperator(span, j) || EndsWithLogicalOperator(span, i))
                    {
                        i = j;
                        continue;
                    }

                    condition = span.Substring(start, i - start).Trim();
                    int contentStart = i;
                    while (contentStart < len && char.IsWhiteSpace(span[contentStart])) contentStart++;
                    var remainder = span.Substring(contentStart);
                    SplitInlineIfBranches(remainder, out whenTrue, out whenFalse);
                    // DEBUG: append hidden marker to see parsed parts in rendered output (temporary)
                    // whenTrue = whenTrue + "/*DEBUG[cond=" + condition + ";whenTrue=" + whenTrue + ";whenFalse=" + whenFalse + "]*/";
                    return;
                }
            }
            i++;
        }

        condition = span.Substring(start, i - start).Trim();
        var tail = i < len ? span.Substring(i) : string.Empty;
        SplitInlineIfBranches(tail, out whenTrue, out whenFalse);
        // DEBUG: append hidden marker to see parsed parts in rendered output (temporary)
        // whenTrue = whenTrue + "/*DEBUG[cond=" + condition + ";whenTrue=" + whenTrue + ";whenFalse=" + whenFalse + "]*/";
    }

    private static bool StartsWithBinaryOperator(string text, int index)
    {
        if (index >= text.Length) return false;
        switch (text[index])
        {
            case '=':
                // Support single '=' and '=='
                return true;
            case '!':
                return index + 1 < text.Length && text[index + 1] == '=';
            case '>':
                return true;
            case '<':
                return true;
            default:
                return false;
        }
    }

    private static bool StartsWithLogicalOperator(string text, int index)
    {
        if (index >= text.Length) return false;
        // "and" (3 chars)
        if (index + 3 <= text.Length && string.Compare(text, index, "and", 0, 3, StringComparison.OrdinalIgnoreCase) == 0)
        {
            bool beforeOk = index == 0 || !char.IsLetterOrDigit(text[index - 1]);
            bool afterOk = index + 3 >= text.Length || !char.IsLetterOrDigit(text[index + 3]);
            if (beforeOk && afterOk) return true;
        }
        // "or" (2 chars)
        if (index + 2 <= text.Length && string.Compare(text, index, "or", 0, 2, StringComparison.OrdinalIgnoreCase) == 0)
        {
            bool beforeOk = index == 0 || !char.IsLetterOrDigit(text[index - 1]);
            bool afterOk = index + 2 >= text.Length || !char.IsLetterOrDigit(text[index + 2]);
            if (beforeOk && afterOk) return true;
        }
        return false;
    }

    private static bool EndsWithLogicalOperator(string text, int index)
    {
        // index is the position of the whitespace; inspect the preceding word
        if (index <= 0 || index > text.Length) return false;
        int end = index - 1;
        // Skip any trailing whitespace before end (should not be necessary as index is whitespace position)
        while (end >= 0 && char.IsWhiteSpace(text[end])) end--;
        if (end < 0) return false;
        int start = end;
        while (start >= 0 && char.IsLetterOrDigit(text[start])) start--;
        start++;
        if (start > end) return false;
        var word = text.Substring(start, end - start + 1);
        if (string.Equals(word, "and", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(word, "or", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(word, "not", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool IsBinaryOperatorChar(char ch)
    {
        return ch == '=' || ch == '!' || ch == '>' || ch == '<';
    }

    private static void SplitInlineIfBranches(string remainder, out string whenTrue, out string whenFalse)
    {
        whenTrue = remainder ?? string.Empty;
        whenFalse = string.Empty;
        if (string.IsNullOrEmpty(remainder)) return;

        int depth = 0;
        int index = 0;
        while (index < remainder.Length)
        {
            int marker = remainder.IndexOf("$/", index, StringComparison.Ordinal);
            if (marker < 0) break;
            int keywordStart = marker + 2;
            while (keywordStart < remainder.Length && char.IsWhiteSpace(remainder[keywordStart])) keywordStart++;
            int keywordEnd = keywordStart;
            while (keywordEnd < remainder.Length && char.IsLetter(remainder[keywordEnd])) keywordEnd++;
            if (keywordEnd <= keywordStart)
            {
                index = keywordEnd;
                continue;
            }
            var keyword = remainder.Substring(keywordStart, keywordEnd - keywordStart).ToLowerInvariant();
            switch (keyword)
            {
                case "if":
                    depth++;
                    break;
                case "endif":
                    if (depth > 0) depth--;
                    break;
                case "else":
                    if (depth == 0)
                    {
                        whenTrue = remainder.Substring(0, marker);
                        int contentStart = keywordEnd;
                        while (contentStart < remainder.Length && char.IsWhiteSpace(remainder[contentStart])) contentStart++;
                        whenFalse = remainder.Substring(contentStart);
                        return;
                    }
                    break;
                case "elif":
                    // "A $/ elif c B $/ else C": the false branch is the inline if "$/ if c B $/ else C $/ endif"
                    if (depth == 0)
                    {
                        whenTrue = remainder.Substring(0, marker);
                        whenFalse = "$/ if" + remainder.Substring(keywordEnd) + "$/ endif";
                        return;
                    }
                    break;
            }
            index = keywordEnd;
        }
    }

    private static string ExpandInlineForeach(string text, string ctxJson, Dictionary<string, string> loopVars, Regex matcher, Regex reIfInlineEmbedded)
    {
        if (string.IsNullOrEmpty(text)) return text;
        return matcher.Replace(text, m => RenderInlineForeachMatch(m, ctxJson, loopVars, matcher, reIfInlineEmbedded));
    }

    private static string RenderInlineForeachMatch(Match match, string ctxJson, Dictionary<string, string> loopVars, Regex matcher, Regex reIfInlineEmbedded)
    {
        var varName = match.Groups[1].Value;
        var spec = match.Groups[2].Value.Trim();
        var inlineBody = match.Groups[3].Value;

        string pathInline, whereInline, orderInline;
        bool orderDescInline;
        ParseForeachSpec(spec, out pathInline, out whereInline, out orderInline, out orderDescInline);

        var itemsInline = PrepareForeachItems(ctxJson, loopVars, pathInline, whereInline, orderInline, orderDescInline, varName);
        if (itemsInline.Count == 0) return string.Empty;

        var sb = new StringBuilder();
        for (int i = 0; i < itemsInline.Count; i++)
        {
            var itemJson = itemsInline[i];
            var childVars = loopVars != null
                ? new Dictionary<string, string>(loopVars)
                : new Dictionary<string, string>();
            childVars[varName] = itemJson;
            var loopJson = string.Format("{{\"index\":{0},\"count\":{1},\"first\":{2},\"last\":{3}}}",
                i, itemsInline.Count, (i == 0 ? "true" : "false"), (i == itemsInline.Count - 1 ? "true" : "false"));
            childVars["__LOOP__" + varName] = loopJson;

            var iterationContent = inlineBody;
            if (reIfInlineEmbedded.IsMatch(iterationContent))
            {
                iterationContent = ExpandInlineIfs(iterationContent, ctxJson, childVars, reIfInlineEmbedded);
            }
            iterationContent = ExpandInlineForeach(iterationContent, ctxJson, childVars, matcher, reIfInlineEmbedded);
            sb.Append(RenderInline(iterationContent, ctxJson, childVars));
        }
        return sb.ToString();
    }

    private static string RenderInline(string text, string ctxJson, Dictionary<string, string> loopVars)
    {
        // Tokens: $path.to.value$ or ${path.to.value}$, and the escaping forms $'path'$ and $|path|$
        // Path grammar: identifier segments separated by dots, each segment may have an optional numeric index [0]
        // Example matches: S_SCHEMA, source.qualified, source.parts[0].name, part.index()
        // Method-style () only allowed at the end (metadata); intermediate segments cannot have ()
        // One pass over all three forms: a second pass could reinterpret dollars that came from a
        // rendered value rather than from the template.
        return ReToken.Replace(text, m =>
        {
            if (m.Groups[1].Success) return SqlLiteral(ReadPath(ctxJson, loopVars, m.Groups[1].Value));
            if (m.Groups[2].Success) return SqlComment(ReadPath(ctxJson, loopVars, m.Groups[2].Value));
            return ReadPath(ctxJson, loopVars, m.Groups[3].Value);
        });
    }

    // Quote a value as a SQL string literal. Doubling the single quote is not enough: a backslash
    // starts an escape sequence in some targets, a literal newline breaks the generated line, and an
    // embedded pair of dollars would close a dollar-quoted body. The escapes are \\ for a backslash,
    // '' for a quote, \n and \r for line breaks and \x24 for a dollar. A missing value is ''.
    private static string SqlLiteral(string value)
    {
        if (value == null) return "''";
        // Backslashes first, so the escapes introduced below are not escaped again.
        var s = value.Replace("\\", "\\\\");
        s = s.Replace("'", "''");
        s = s.Replace("\r", "\\r");
        s = s.Replace("\n", "\\n");
        s = s.Replace("$", "\\x24");
        return "'" + s + "'";
    }

    // Flatten a value onto one line so it cannot escape a "--" comment, and separate adjacent
    // dollars so the text cannot close a dollar-quoted body.
    private static string SqlComment(string value)
    {
        if (value == null) return string.Empty;
        var s = Regex.Replace(value, "[\\r\\n\\t]+", " ");
        return Regex.Replace(s, "\\$(?=\\$)", m => "$ ");
    }

    private static string ReadPath(string ctxJson, Dictionary<string, string> loopVars, string path)
    {
        try
        {
            var metaValue = ResolveLoopMetadataToken(loopVars, path);
            if (metaValue != null) return metaValue;

            // Determine if the path targets a loop variable first
            if (loopVars != null)
            {
                foreach (var kvp in loopVars)
                {
                    var v = kvp.Key;
                    var itemJson = kvp.Value ?? string.Empty;
                    // If this kvp is a loop metadata entry like __LOOP__<name>, expose properties as <name>.<prop>
                    if (v.StartsWith("__LOOP__", StringComparison.Ordinal))
                    {
                        var lname = v.Substring(8);
                        // Support method-style in tokens/expressions: lname.index() or lname.index
                        var p = path;
                        if (p.EndsWith("()", StringComparison.Ordinal)) p = p.Substring(0, p.Length - 2);
                        if (string.Equals(p, lname + ".index", StringComparison.Ordinal)) return JsonRead(itemJson, "$.index");
                        if (string.Equals(p, lname + ".count", StringComparison.Ordinal)) return JsonRead(itemJson, "$.count");
                        if (string.Equals(p, lname + ".first", StringComparison.Ordinal)) return JsonRead(itemJson, "$.first");
                        if (string.Equals(p, lname + ".last", StringComparison.Ordinal)) return JsonRead(itemJson, "$.last");
                        continue;
                    }
                    if (string.Equals(path, v, StringComparison.Ordinal))
                    {
                        // Entire item
                        return JsonRead(itemJson, "$");
                    }
                    if (path.StartsWith(v + ".", StringComparison.Ordinal))
                    {
                        var innerPath = path.Substring(v.Length + 1);
                        // strip trailing () if present (method form should map to metadata; if not, treat as normal path without ())
                        if (innerPath.EndsWith("()", StringComparison.Ordinal)) innerPath = innerPath.Substring(0, innerPath.Length - 2);
                        var inner = BuildJsonPath(innerPath);
                        return JsonRead(itemJson, inner);
                    }
                }
            }

            // Fallback to global context
            var jsonPath = BuildJsonPath(path);
            return JsonRead(ctxJson, jsonPath);
        }
        catch
        {
            return string.Empty;
        }
    }


    private static IEnumerable<string> EnumerateJsonArray(string ctxJson, string path, Dictionary<string, string> loopVars)
    {
        if (string.IsNullOrEmpty(ctxJson)) ctxJson = string.Empty;

        // Resolve against loop variable if referenced; otherwise use global context
        string baseJson = ctxJson;
        string jsonPath;
        if (loopVars != null)
        {
            foreach (var kvp in loopVars)
            {
                var v = kvp.Key;
                if (string.Equals(path, v, StringComparison.Ordinal))
                {
                    baseJson = kvp.Value ?? string.Empty;
                    jsonPath = "$";
                    goto HavePath;
                }
                if (path.StartsWith(v + ".", StringComparison.Ordinal))
                {
                    baseJson = kvp.Value ?? string.Empty;
                    jsonPath = BuildJsonPath(path.Substring(v.Length + 1));
                    goto HavePath;
                }
            }
        }
        jsonPath = path.StartsWith("$", StringComparison.Ordinal) ? path : BuildJsonPath(path);

    HavePath:
        return OpenJsonValues(baseJson, jsonPath);
    }

#if !SISULA_TEST
    // OpenJsonValues, JsonRead and ExecScalar are the only members that talk to SQL Server.
    // A test build defines SISULA_TEST and gets JsonRead and OpenJsonValues from
    // tests/SqlJsonEmulation.cs, which emulates the three JSON functions without a server.
    private static List<string> OpenJsonValues(string baseJson, string jsonPath)
    {
        var list = new List<string>();
        using (var conn = new SqlConnection("context connection=true"))
        using (var cmd = conn.CreateCommand())
        {
            conn.Open();
            // [key] is text, which sorts 0, 1, 10, 11, 2 once an array has more than ten elements, so
            // the order is the number where there is one. Property names do not cast, and keep their order.
            cmd.CommandText = "SELECT [value] FROM OPENJSON(@j, @p) ORDER BY TRY_CAST([key] AS int), [key]";
            var pj = cmd.Parameters.Add("@j", SqlDbType.NVarChar, -1); pj.Value = (object)baseJson ?? string.Empty;
            var pp = cmd.Parameters.Add("@p", SqlDbType.NVarChar, 4000); pp.Value = (object)jsonPath ?? string.Empty;
            using (var rdr = cmd.ExecuteReader())
            {
                while (rdr.Read())
                {
                    // OPENJSON returns NVARCHAR(MAX) for value in default schema
                    list.Add(rdr.IsDBNull(0) ? string.Empty : rdr.GetString(0));
                }
            }
        }
        return list;
    }

    private static string JsonRead(string json, string jsonPath)
    {
        if (string.IsNullOrEmpty(json)) return string.Empty;
        // Prefer scalar via JSON_VALUE (NVARCHAR(4000)); otherwise fall back to JSON_QUERY (NVARCHAR(MAX))
        var scalar = ExecScalar("SELECT JSON_VALUE(@j, @p)", json, jsonPath);
        if (!string.IsNullOrEmpty(scalar)) return scalar;
        var complex = ExecScalar("SELECT JSON_QUERY(@j, @p)", json, jsonPath);
        return complex ?? string.Empty;
    }

    private static string ExecScalar(string sql, string json, string path)
    {
        using (var conn = new SqlConnection("context connection=true"))
        using (var cmd = conn.CreateCommand())
        {
            conn.Open();
            cmd.CommandText = sql;
            var pj = cmd.Parameters.Add("@j", SqlDbType.NVarChar, -1); pj.Value = (object)json ?? string.Empty;
            var pp = cmd.Parameters.Add("@p", SqlDbType.NVarChar, 4000); pp.Value = (object)path ?? string.Empty;
            var result = cmd.ExecuteScalar();
            return result == null || result is DBNull ? null : (string)result;
        }
    }
#endif


    private static string BuildJsonPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return "$";
        if (path.StartsWith("$", StringComparison.Ordinal)) return path;
        var sb = new StringBuilder("$");
        var segments = path.Split('.');
        foreach (var segment in segments)
        {
            if (string.IsNullOrEmpty(segment)) continue;
            int bracketIndex = segment.IndexOf('[');
            var prop = bracketIndex >= 0 ? segment.Substring(0, bracketIndex) : segment;
            var suffix = bracketIndex >= 0 ? segment.Substring(bracketIndex) : string.Empty;
            if (!string.IsNullOrEmpty(prop))
            {
                sb.Append('.').Append('"').Append(prop.Replace("\"", "\"\"")).Append('"');
            }
            if (!string.IsNullOrEmpty(suffix))
            {
                sb.Append(suffix);
            }
        }
        return sb.ToString();
    }

    private static string TryResolveLoopMetadata(Dictionary<string, string> loopVars, string token, string currentVar)
    {
        if (loopVars == null || string.IsNullOrEmpty(token)) return null;
        // Attempt exact match first (token already includes variable name)
        var meta = ResolveLoopMetadataToken(loopVars, token);
        if (meta != null) return meta;
        if (!string.IsNullOrEmpty(currentVar) && !token.StartsWith(currentVar + ".", StringComparison.Ordinal))
        {
            meta = ResolveLoopMetadataToken(loopVars, currentVar + "." + token);
            if (meta != null) return meta;
        }
        return null;
    }

    private static object ConvertLoopMetadataValue(string raw)
    {
        if (raw == null) return null;
        double d;
        if (TryParseDoubleInvariant(raw, out d)) return d;
        if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(raw, "null", StringComparison.OrdinalIgnoreCase)) return null;
        return raw;
    }

    private static string ResolveLoopMetadataToken(Dictionary<string, string> loopVars, string path)
    {
        if (loopVars == null || string.IsNullOrEmpty(path)) return null;
        int dot = path.IndexOf('.');
        if (dot <= 0) return null;
        var varName = path.Substring(0, dot);
        var remainder = path.Substring(dot + 1);
        if (string.IsNullOrEmpty(remainder)) return null;
        if (remainder.EndsWith("()", StringComparison.Ordinal)) remainder = remainder.Substring(0, remainder.Length - 2);
        if (!IsLoopMetadataProperty(remainder)) return null;
        string metaJson;
        if (!loopVars.TryGetValue("__LOOP__" + varName, out metaJson)) return null;
        return JsonRead(metaJson, "$." + remainder);
    }

    private static bool IsLoopMetadataProperty(string name)
    {
        return string.Equals(name, "index", StringComparison.Ordinal)
            || string.Equals(name, "count", StringComparison.Ordinal)
            || string.Equals(name, "first", StringComparison.Ordinal)
            || string.Equals(name, "last", StringComparison.Ordinal);
    }
}
