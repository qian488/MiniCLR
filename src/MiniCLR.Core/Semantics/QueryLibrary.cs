using MiniCLR.Core.Ast;
using MiniCLR.Core.Diagnostics;
using MiniCLR.Core.Lexing;
using MiniCLR.Core.Parsing;

namespace MiniCLR.Core.Semantics;

internal static class QueryLibrary
{
    internal static readonly IReadOnlyList<TypeDeclaration> Types = ParseTypes();

    private static IReadOnlyList<TypeDeclaration> ParseTypes()
    {
        const string source = """
            namespace MiniCLR {
                delegate void QueryProducer<T>();

                class Query<T> {
                    private QueryProducer<T> producer;

                    Query(QueryProducer<T> produce) { producer = produce; }

                    T[] ToArray() {
                        T[] items = new T[4];
                        int count = 0;
                        foreach (T value in this) {
                            if (count == items.Length) {
                                T[] larger = new T[items.Length * 2];
                                for (int i = 0; i < count; i++) larger[i] = items[i];
                                items = larger;
                            }
                            items[count++] = value;
                        }
                        T[] result = new T[count];
                        for (int i = 0; i < count; i++) result[i] = items[i];
                        return result;
                    }
                }

                class QueryGroup<K, T> {
                    private K groupKey;
                    private T[] groupValues;
                    K Key { get { return groupKey; } }
                    T[] Values { get { return groupValues; } }

                    QueryGroup(K key, T[] values) {
                        groupKey = key;
                        groupValues = values;
                    }
                }

                class QueryOrder<T> {
                    static int CompareString(string left, string right) {
                        if (left == null) { if (right == null) { return 0; } return -1; }
                        if (right == null) { return 1; }
                        int i = 0;
                        while (i < left.Length && i < right.Length) {
                            if (left[i] < right[i]) { return -1; }
                            if (left[i] > right[i]) { return 1; }
                            i++;
                        }
                        return left.Length - right.Length;
                    }
                }
            }
            """;
        var diagnostics = new DiagnosticBag();
        var program = Parser.Parse(Lexer.Tokenize(source, diagnostics), diagnostics);
        if (diagnostics.HasErrors)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, diagnostics.Items));
        }
        return program.Types;
    }
}
