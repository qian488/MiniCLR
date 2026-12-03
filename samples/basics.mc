// basics.mc —— 变量、运算、条件、循环与打印。
int a = 7;
int b = 3;

print("a + b = ");
print(a + b);
println();

print("a * b = ");
print(a * b);
println();

print("a / b = ");
print(a / b);
println();

print("a % b = ");
print(a % b);
println();

// 浮点数与自动提升
float ratio = a / 2.0;
print("a / 2.0 = ");
print(ratio);
println();

// 条件分支
if (a > b)
{
    print("a 大于 b");
}
else
{
    print("a 不大于 b");
}
println();

// while 循环：累加 0..9
int i = 0;
int sum = 0;
while (i < 10)
{
    sum += i;
    i++;
}
print("0..9 之和 = ");
print(sum);
println();

// for 循环：偶数求和
int even = 0;
for (int k = 0; k <= 20; k++)
{
    if (k % 2 != 0)
    {
        continue;
    }

    if (k > 16)
    {
        break;
    }

    even += k;
}
print("0..16 的偶数之和 = ");
print(even);
println();

// 字符与布尔
char ch = 'M';
bool flag = sum > 100;
print("字符 = ");
print(ch);
print("，布尔 = ");
print(flag);
println();
