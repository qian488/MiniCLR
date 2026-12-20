using MiniCLR.Core.Ast;
using MiniCLR.Core.Diagnostics;
using MiniCLR.Core.Lexing;
using MiniCLR.Core.Parsing;

namespace MiniCLR.Core.Semantics;

internal static class QueryLibrary
{
    internal static readonly IReadOnlyList<TypeDeclaration> Types = ParseTypes();
    internal static readonly TypeDeclaration LookupTemplate = Types.Single(type => type.Name == "MiniCLR.QueryLookup");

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

                class QueryBucket<K, T> {
                    K key;
                    int hash;
                    QueryBucket<K, T> collision;
                    QueryBucket<K, T> next;
                    T[] items;
                    int count;

                    QueryBucket(K value, int code) {
                        key = value;
                        hash = code;
                        items = new T[1];
                    }

                    void Add(T value) {
                        if (count == items.Length) {
                            T[] larger = new T[count * 2];
                            for (int i = 0; i < count; i++) larger[i] = items[i];
                            items = larger;
                        }
                        items[count++] = value;
                    }

                    T[] CopyItems() {
                        T[] result = new T[count];
                        for (int i = 0; i < count; i++) result[i] = items[i];
                        return result;
                    }
                }

                class QueryLookup<K, T> {
                    private QueryBucket<K, T>[] table;
                    private QueryBucket<K, T> first;
                    private QueryBucket<K, T> last;
                    private int count;
                    QueryBucket<K, T> First { get { return first; } }

                    QueryLookup() { table = new QueryBucket<K, T>[4]; }

                    // These two bodies are replaced with closed-key intrinsics during compilation.
                    private static int KeyHash(K key) { return 0; }
                    private static bool KeysEqual(K left, K right) { return false; }

                    QueryBucket<K, T> Find(K key) { return FindBucket(key, KeyHash(key)); }

                    private QueryBucket<K, T> FindBucket(K key, int hash) {
                        QueryBucket<K, T> bucket = table[hash & (table.Length - 1)];
                        while (bucket != null) {
                            if (bucket.hash == hash && KeysEqual(bucket.key, key)) return bucket;
                            bucket = bucket.collision;
                        }
                        return null;
                    }

                    void Add(K key, T value) {
                        int hash = KeyHash(key);
                        QueryBucket<K, T> bucket = FindBucket(key, hash);
                        if (bucket == null) {
                            if (count == table.Length) Grow();
                            bucket = new QueryBucket<K, T>(key, hash);
                            int slot = hash & (table.Length - 1);
                            bucket.collision = table[slot];
                            table[slot] = bucket;
                            if (last == null) first = bucket;
                            else last.next = bucket;
                            last = bucket;
                            count++;
                        }
                        bucket.Add(value);
                    }

                    private void Grow() {
                        QueryBucket<K, T>[] larger = new QueryBucket<K, T>[table.Length * 2];
                        QueryBucket<K, T> bucket = first;
                        while (bucket != null) {
                            int slot = bucket.hash & (larger.Length - 1);
                            bucket.collision = larger[slot];
                            larger[slot] = bucket;
                            bucket = bucket.next;
                        }
                        table = larger;
                    }

                    T[] GetValues(K key) {
                        QueryBucket<K, T> bucket = Find(key);
                        return bucket == null ? new T[0] : bucket.CopyItems();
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
