// exceptions.mc —— try / catch / finally 与运行时错误处理。
class Account
{
    int balance;

    Account(int initial)
    {
        balance = initial;
    }

    void Withdraw(int amount)
    {
        if (amount > balance)
        {
            throw new exception("余额不足");
        }

        balance = balance - amount;
    }

    int Balance()
    {
        return balance;
    }
}

Account account = new Account(100);
print("初始余额 = ");
print(account.Balance());
println();

account.Withdraw(30);
print("取出 30 后余额 = ");
print(account.Balance());
println();

// 用户异常
try
{
    account.Withdraw(500);
    print("本行不应执行");
}
catch (exception e)
{
    print("捕获异常：");
    print(e.Message);
}

println();

// 运行时异常：数组越界
try
{
    int[] data = new int[3];
    data[10] = 1;
}
catch (exception e)
{
    print("捕获数组越界");
}

println();

// 运行时异常：除零
try
{
    int zero = 0;
    print(10 / zero);
}
catch (exception e)
{
    print("捕获除以零");
}

println();

// finally 总会执行
int marker = 0;
try
{
    marker = 1;
}
finally
{
    marker = marker + 10;
}

print("finally 之后 marker = ");
print(marker);
println();
