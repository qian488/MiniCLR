// readme.mc —— README 中的示例程序：输出 80。
class Player
{
    int hp = 100;

    void TakeDamage(int damage)
    {
        hp = hp - damage;
    }
}

Player player = new Player();
player.TakeDamage(20);
print(player.hp);
