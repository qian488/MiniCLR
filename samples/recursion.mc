// recursion.mc —— 递归与算法示例：阶乘、斐波那契、汉诺塔与二分查找。
class Algorithms
{
    static int Factorial(int n)
    {
        if (n <= 1)
        {
            return 1;
        }

        return n * Factorial(n - 1);
    }

    static int Fibonacci(int n)
    {
        if (n < 2)
        {
            return n;
        }

        return Fibonacci(n - 1) + Fibonacci(n - 2);
    }

    static int BinarySearch(int[] data, int target)
    {
        int low = 0;
        int high = data.Length - 1;

        while (low <= high)
        {
            int mid = (low + high) / 2;
            if (data[mid] == target)
            {
                return mid;
            }

            if (data[mid] < target)
            {
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return -1;
    }

    static int Counter = 0;

    static void Hanoi(int n, int fromPeg, int toPeg, int viaPeg)
    {
        if (n == 0)
        {
            return;
        }

        Hanoi(n - 1, fromPeg, viaPeg, toPeg);
        Counter = Counter + 1;
        Hanoi(n - 1, viaPeg, toPeg, fromPeg);
    }
}

print("5! = ");
print(Algorithms.Factorial(5));
println();

print("斐波那契前 10 项: ");
for (int i = 0; i < 10; i++)
{
    print(Algorithms.Fibonacci(i));
    print(" ");
}

println();

int[] sorted = new int[8];
for (int i = 0; i < sorted.Length; i++)
{
    sorted[i] = i * 3;
}

print("查找 18 的下标 = ");
print(Algorithms.BinarySearch(sorted, 18));
println();

print("查找 17 的下标 = ");
print(Algorithms.BinarySearch(sorted, 17));
println();

Algorithms.Hanoi(6, 1, 3, 2);
print("汉诺塔 6 层移动次数 = ");
print(Algorithms.Counter);
println();
