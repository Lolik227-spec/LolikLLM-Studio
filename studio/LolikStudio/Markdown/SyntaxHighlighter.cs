namespace LolikStudio.Markdown;

public enum CodeTokenKind { Plain, Keyword, String, Comment, Number, Type }

public readonly record struct CodeToken(string Text, CodeTokenKind Kind);

/// <summary>Tiny hand-written highlighter for the languages the product cares about. No regex backtracking.</summary>
public static class SyntaxHighlighter
{
    private static readonly HashSet<string> CKeywords = new(StringComparer.Ordinal)
    {
        "int","long","short","char","float","double","void","signed","unsigned","const","volatile","static",
        "extern","struct","union","enum","typedef","sizeof","if","else","for","while","do","switch","case",
        "default","break","continue","return","goto","inline","register","auto","restrict","_Atomic","bool"
    };

    private static readonly HashSet<string> CppKeywords = new(CKeywords, StringComparer.Ordinal)
    {
        "class","public","private","protected","virtual","override","final","new","delete","namespace","using",
        "template","typename","this","nullptr","true","false","try","catch","throw","noexcept","constexpr",
        "consteval","decltype","auto","operator","friend","explicit","mutable","static_cast","dynamic_cast",
        "reinterpret_cast","const_cast","std","uint8_t","uint16_t","uint32_t","uint64_t","int8_t","int16_t",
        "int32_t","int64_t","size_t","wchar_t","char8_t","char16_t","char32_t","concept","requires","co_await",
        "co_return","co_yield"
    };

    private static readonly HashSet<string> CsKeywords = new(StringComparer.Ordinal)
    {
        "abstract","as","base","bool","break","byte","case","catch","char","checked","class","const","continue",
        "decimal","default","delegate","do","double","else","enum","event","explicit","extern","false","finally",
        "fixed","float","for","foreach","goto","if","implicit","in","int","interface","internal","is","lock",
        "long","namespace","new","null","object","operator","out","override","params","private","protected",
        "public","readonly","ref","return","sbyte","sealed","short","sizeof","stackalloc","static","string",
        "struct","switch","this","throw","true","try","typeof","uint","ulong","unchecked","unsafe","ushort",
        "using","virtual","void","volatile","while","async","await","var","record","init","required","with",
        "yield","partial","get","set","value","when","nameof","dynamic"
    };

    private static readonly HashSet<string> PyKeywords = new(StringComparer.Ordinal)
    {
        "False","None","True","and","as","assert","async","await","break","class","continue","def","del","elif",
        "else","except","finally","for","from","global","if","import","in","is","lambda","nonlocal","not","or",
        "pass","raise","return","try","while","with","yield","match","case","self","print"
    };

    private static readonly HashSet<string> JsKeywords = new(StringComparer.Ordinal)
    {
        "break","case","catch","class","const","continue","debugger","default","delete","do","else","export",
        "extends","false","finally","for","function","if","import","in","instanceof","let","new","null","return",
        "static","super","switch","this","throw","true","try","typeof","var","void","while","with","yield","async",
        "await","of","get","set","from","as"
    };

    private static readonly HashSet<string> TsKeywords = new(JsKeywords, StringComparer.Ordinal)
    {
        "interface","type","enum","implements","private","protected","public","readonly","abstract","declare",
        "namespace","module","keyof","infer","is","asserts","unknown","never","any","number","string","boolean",
        "symbol","bigint","object","undefined","satisfies","override","accessor"
    };

    private static readonly HashSet<string> JsonKeywords = new(StringComparer.Ordinal) { "true", "false", "null" };

    private static readonly HashSet<string> SqlKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "select","from","where","insert","into","values","update","set","delete","create","table","alter","drop",
        "index","view","join","inner","left","right","full","outer","on","as","and","or","not","null","is","in",
        "between","like","group","by","order","having","limit","offset","union","all","distinct","case","when",
        "then","else","end","primary","key","foreign","references","constraint","default","unique","check",
        "begin","commit","rollback","transaction","with","returning","exists","asc","desc","count","sum","avg",
        "min","max","coalesce","cast","int","integer","text","varchar","real","double","boolean","date","timestamp",
        "pragma","explain","analyze","vacuum"
    };

    private static readonly HashSet<string> PowerShellKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "begin","break","catch","class","continue","data","define","do","dynamicparam","else","elseif","end",
        "enum","exit","filter","finally","for","foreach","from","function","hidden","if","in","inlinescript",
        "parallel","param","process","return","sequence","static","switch","throw","trap","try","until","using",
        "var","while","workflow","write-output","write-host","get-item","set-item","remove-item","new-item",
        "get-childitem","test-path","start-process","stop-process","invoke-command","invoke-expression",
        "select-object","where-object","foreach-object","sort-object","measure-object","convertto-json",
        "convertfrom-json","out-string","out-file","get-content","set-content","copy-item","move-item"
    };

    private static readonly HashSet<string> BashKeywords = new(StringComparer.Ordinal)
    {
        "if","then","else","elif","fi","for","while","until","do","done","case","esac","in","function","select",
        "time","coproc","break","continue","return","exit","local","export","readonly","declare","unset",
        "shift","source","alias","eval","exec","trap","set","echo","printf","read","cd","pwd","test","true",
        "false","sudo","grep","sed","awk","cat","ls","mkdir","rm","cp","mv","chmod","chown","curl","wget"
    };

    public static List<CodeToken> Highlight(string? code, string? language)
    {
        var tokens = new List<CodeToken>();
        if (string.IsNullOrEmpty(code)) return tokens;

        var lang = Normalize(language);
        var keywords = lang switch
        {
            "c" => CKeywords,
            "cpp" => CppKeywords,
            "csharp" => CsKeywords,
            "python" => PyKeywords,
            "typescript" => TsKeywords,
            "javascript" => JsKeywords,
            "json" => JsonKeywords,
            "sql" => SqlKeywords,
            "powershell" => PowerShellKeywords,
            "bash" => BashKeywords,
            _ => null
        };

        bool supportsLineComment = lang is "c" or "cpp" or "csharp" or "javascript" or "typescript" or "json";
        bool supportsHashComment = lang is "python" or "bash" or "powershell";
        bool supportsDashComment = lang == "sql";
        bool supportsBlockComment = lang is "c" or "cpp" or "csharp" or "javascript" or "typescript" or "sql";
        bool supportsBacktick = lang is "javascript" or "typescript" or "powershell";
        bool supportsDollarVariable = lang is "bash" or "powershell" or "sql";

        int i = 0;
        var plain = new System.Text.StringBuilder();

        void FlushPlain()
        {
            if (plain.Length == 0) return;
            tokens.Add(new CodeToken(plain.ToString(), CodeTokenKind.Plain));
            plain.Clear();
        }

        while (i < code.Length)
        {
            char c = code[i];

            // PowerShell block comment <# ... #>
            if (lang == "powershell" && c == '<' && i + 1 < code.Length && code[i + 1] == '#')
            {
                FlushPlain();
                int end = code.IndexOf("#>", i + 2, StringComparison.Ordinal);
                end = end < 0 ? code.Length : end + 2;
                tokens.Add(new CodeToken(code[i..end], CodeTokenKind.Comment));
                i = end;
                continue;
            }

            // SQL line comment -- ...
            if (supportsDashComment && c == '-' && i + 1 < code.Length && code[i + 1] == '-')
            {
                FlushPlain();
                int end = code.IndexOf('\n', i);
                if (end < 0) end = code.Length;
                tokens.Add(new CodeToken(code[i..end], CodeTokenKind.Comment));
                i = end;
                continue;
            }

            // Line comments
            if (supportsLineComment && c == '/' && i + 1 < code.Length && code[i + 1] == '/')
            {
                FlushPlain();
                int end = code.IndexOf('\n', i);
                if (end < 0) end = code.Length;
                tokens.Add(new CodeToken(code[i..end], CodeTokenKind.Comment));
                i = end;
                continue;
            }
            if (supportsHashComment && c == '#')
            {
                FlushPlain();
                int end = code.IndexOf('\n', i);
                if (end < 0) end = code.Length;
                tokens.Add(new CodeToken(code[i..end], CodeTokenKind.Comment));
                i = end;
                continue;
            }

            // Block comments
            if (supportsBlockComment && c == '/' && i + 1 < code.Length && code[i + 1] == '*')
            {
                FlushPlain();
                int end = code.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? code.Length : end + 2;
                tokens.Add(new CodeToken(code[i..end], CodeTokenKind.Comment));
                i = end;
                continue;
            }

            // Python triple-quoted strings (before generic strings)
            if (lang == "python" && (c == '"' || c == '\'') && i + 2 < code.Length &&
                code[i + 1] == c && code[i + 2] == c)
            {
                FlushPlain();
                var triple = new string(c, 3);
                int end = code.IndexOf(triple, i + 3, StringComparison.Ordinal);
                end = end < 0 ? code.Length : end + 3;
                tokens.Add(new CodeToken(code[i..end], CodeTokenKind.String));
                i = end;
                continue;
            }

            // Variables ($var in shell / PowerShell, @var in SQL)
            if (supportsDollarVariable && (c == '$' || (lang == "sql" && c == '@')))
            {
                int start = i;
                i++;
                while (i < code.Length && IsIdentChar(code[i])) i++;
                if (i > start + 1)
                {
                    FlushPlain();
                    tokens.Add(new CodeToken(code[start..i], CodeTokenKind.Type));
                    continue;
                }
                i = start;
            }

            // Strings
            if (c == '"' || c == '\'' || (c == '`' && supportsBacktick))
            {
                FlushPlain();
                char quote = c;
                int start = i;
                i++;
                while (i < code.Length)
                {
                    // SQL escapes a quote by doubling it.
                    if (lang == "sql" && quote == '\'' && code[i] == '\'' && i + 1 < code.Length && code[i + 1] == '\'')
                    { i += 2; continue; }
                    if (code[i] == '\\' && i + 1 < code.Length) { i += 2; continue; }
                    if (code[i] == quote) { i++; break; }
                    if (quote != '`' && code[i] == '\n') break;
                    i++;
                }
                tokens.Add(new CodeToken(code[start..i], CodeTokenKind.String));
                continue;
            }

            // Numbers
            if (char.IsDigit(c) && (i == 0 || !IsIdentChar(code[i - 1])))
            {
                FlushPlain();
                int start = i;
                while (i < code.Length && (char.IsLetterOrDigit(code[i]) || code[i] is '.' or '_' or 'x' or 'X' ||
                       (code[i] is '+' or '-') && i > start && (code[i - 1] is 'e' or 'E')))
                    i++;
                tokens.Add(new CodeToken(code[start..i], CodeTokenKind.Number));
                continue;
            }

            // Identifiers
            if (char.IsLetter(c) || c == '_')
            {
                FlushPlain();
                int start = i;
                while (i < code.Length && IsIdentChar(code[i])) i++;
                var word = code[start..i];
                if (keywords != null && keywords.Contains(word))
                    tokens.Add(new CodeToken(word, CodeTokenKind.Keyword));
                else
                    tokens.Add(new CodeToken(word, CodeTokenKind.Plain));
                continue;
            }

            plain.Append(c);
            i++;
        }

        FlushPlain();
        return tokens;
    }

    private static bool IsIdentChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static string Normalize(string? lang)
    {
        return (lang ?? "").Trim().ToLowerInvariant() switch
        {
            "c" => "c",
            "h" => "c",
            "cpp" or "c++" or "cc" or "cxx" or "hpp" => "cpp",
            "cs" or "csharp" or "c#" or "dotnet" => "csharp",
            "py" or "python" => "python",
            "js" or "javascript" or "node" or "jsx" => "javascript",
            "ts" or "typescript" or "tsx" => "typescript",
            "json" or "jsonc" => "json",
            "sql" or "sqlite" or "postgres" or "postgresql" or "mysql" or "tsql" => "sql",
            "ps1" or "powershell" or "pwsh" or "ps" => "powershell",
            "bash" or "sh" or "shell" or "zsh" or "console" => "bash",
            _ => ""
        };
    }
}
