// collections.mc —— 数组、foreach 与字符串处理。
int[] numbers = new int[6];

for (int i = 0; i < numbers.Length; i++)
{
    numbers[i] = i * i;
}

int total = 0;
foreach (int value in numbers)
{
    total += value;
}

print("平方和 = ");
print(total);
println();

// 字符串：长度、拼接、大小写、子串与查找
string greeting = "Hello";
string target = "MiniCLR";

string message = greeting + ", " + target + "!";
print(message);
println();

print("长度 = ");
print(message.Length);
println();

print("大写 = ");
print(message.ToUpper());
println();

print("小写 = ");
print(message.ToLower());
println();

print("子串 = ");
print(message.Substring(7, 7));
println();

print("查找 \"CLR\" 的位置 = ");
print(message.IndexOf("CLR"));
println();

if (message.Contains("MiniCLR"))
{
    print("包含 MiniCLR");
}

println();

// 字符串数组
string[] words = new string[3];
words[0] = "alpha";
words[1] = "beta";
words[2] = "gamma";

foreach (string word in words)
{
    print(word);
    print(" ");
}

println();
