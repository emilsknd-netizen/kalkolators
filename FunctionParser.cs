using Kalkolators.Engine;

namespace Kalkolators;

/// <summary>Turns text like "2sin(x) + x^2/3" into a function of x (used by Graphing mode).</summary>
public static class FunctionParser
{
    public static Func<double, double> Parse(string text)
    {
        var node = Ast.Parse(text);
        if (node is Eq) throw new FormatException("Type only the right-hand side of y = …");
        return Ast.Compile(node);
    }
}
