// oop.mc —— 类、构造函数、属性、继承、虚方法重写与接口。
interface IShape
{
    int Area();
}

class Shape
{
    protected string name;

    Shape(string shapeName)
    {
        name = shapeName;
    }

    string Name()
    {
        return name;
    }

    virtual int Sides()
    {
        return 0;
    }
}

class Rectangle extends Shape implements IShape
{
    int width;
    int height;

    Rectangle(int w, int h) : base("rectangle")
    {
        width = w;
        height = h;
    }

    override int Sides()
    {
        return 4;
    }

    int Area()
    {
        return width * height;
    }

    int Perimeter
    {
        get { return 2 * (width + height); }
    }
}

class Square extends Rectangle
{
    Square(int side) : base(side, side)
    {
    }

    override int Sides()
    {
        return 4;
    }
}

Rectangle rect = new Rectangle(3, 4);
print("矩形周长 = ");
print(rect.Perimeter);
println();

// 通过基类引用做虚分派
Shape shape = rect;
print("形状名 = ");
print(shape.Name());
print("，边数 = ");
print(shape.Sides());
println();

// 通过接口调用
IShape asShape = rect;
print("面积 = ");
print(asShape.Area());
println();

Square square = new Square(5);
print("正方形面积 = ");
print(square.Area());
println();

// is 判定
Shape another = square;
if (another is Square)
{
    print("another 是 Square 实例");
}
println();

// 静态成员
class Counter
{
    static int instances = 0;

    static int Instances()
    {
        return instances;
    }

    static void Count()
    {
        instances = instances + 1;
    }
}

Counter.Count();
Counter.Count();
Counter.Count();
print("计数器 = ");
print(Counter.Instances());
println();
