namespace Mika.Core;

internal sealed class RuleCondition
{
    readonly Func<Entry,DateTime,bool> match;
    public bool Matches(Entry entry, DateTime created) => match(entry,created);

    public RuleCondition(string expression)
    {
        if (expression.Length > 1024) throw new FormatException("规则过长");
        match = Parse(expression.Trim(),0);
    }

    static Func<Entry,DateTime,bool> Parse(string text,int depth)
    {
        if (depth > 12) throw new FormatException("条件嵌套超过 12 层");
        int open = text.IndexOf('(');
        if (open < 0 || text[..open] is not ("AND" or "OR" or "NOT")) return new NameQuery(text).Matches;
        if (!text.EndsWith(')')) throw new FormatException("条件缺少右括号");
        var op = text[..open];
        List<Func<Entry,DateTime,bool>> values = [];
        int level = 0, start = open+1;
        bool quoted = false;
        for (int i=start;i<text.Length;i++)
        {
            char ch = text[i];
            if (ch == '"') quoted = !quoted;
            if (quoted) continue;
            if (ch == '(') level++;
            if (ch == ')' && i != text.Length-1 && --level < 0) throw new FormatException("括号不匹配");
            if ((ch == ',' || i == text.Length-1) && level == 0)
            {
                values.Add(Parse(text[start..i].Trim(),depth+1));
                start = i+1;
            }
        }
        if (level != 0 || quoted || values.Count == 0 || op == "NOT" && values.Count != 1)
            throw new FormatException("条件参数无效");
        return op switch
        {
            "AND" => (e,t) => values.All(v => v(e,t)),
            "OR" => (e,t) => values.Any(v => v(e,t)),
            _ => (e,t) => !values[0](e,t)
        };
    }
}
