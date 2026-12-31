var account = new Account("Ann");
account.Deposit(50m);
try
{
    account.Withdraw(80m);
}
catch (RefusedException e)
{
    Console.WriteLine($"Refused: {e.Message}");
}
Console.WriteLine($"{account.Owner} has {account.Balance}");

class RefusedException(string message) : Exception(message);

class Account
{
    public string Owner { get; }
    public decimal Balance { get; private set; }

    public Account(string owner)
    {
        if (owner == null) throw new ArgumentNullException(nameof(owner));
        Owner = owner;
    }

    public void Deposit(decimal amount) => Balance += amount;

    public void Withdraw(decimal amount)
    {
        if (amount > Balance) throw new RefusedException("not enough");
        Balance -= amount;
    }
}
