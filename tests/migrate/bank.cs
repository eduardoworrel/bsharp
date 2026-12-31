using System;
using System.Collections.Generic;

namespace Bank;

public class InsufficientFundsException : Exception
{
    public decimal Missing { get; }
    public InsufficientFundsException(decimal missing) : base($"missing {missing}") { Missing = missing; }
}

/// <summary>An account with its history.</summary>
public class Account
{
    private readonly List<string> _history = new List<string>();
    public string Owner { get; }
    public decimal Balance { get; private set; }
    public IReadOnlyList<string> History => _history;

    public Account(string owner, decimal initial)
    {
        if (string.IsNullOrWhiteSpace(owner)) throw new ArgumentException("owner is required");
        Owner = owner;
        Balance = initial;
    }

    public void Deposit(decimal amount)
    {
        if (amount <= 0) throw new ArgumentOutOfRangeException(nameof(amount));
        Balance += amount;
        _history.Add($"+{amount}");
    }

    public void Withdraw(decimal amount)
    {
        if (amount > Balance) throw new InsufficientFundsException(amount - Balance);
        Balance -= amount;
        _history.Add($"-{amount}");
    }

    public static void Transfer(Account from, Account to, decimal amount)
    {
        from.Withdraw(amount);
        to.Deposit(amount);
    }
}

public static class Program
{
    public static void Main()
    {
        var ann = new Account("Ann", 100m);
        var bob = new Account("Bob", 20.50m);
        ann.Deposit(50m);
        Account.Transfer(ann, bob, 30m);
        Console.WriteLine($"{ann.Owner}: {ann.Balance}");
        Console.WriteLine($"{bob.Owner}: {bob.Balance}");
        try
        {
            Account.Transfer(bob, ann, 1000m);
        }
        catch (InsufficientFundsException e)
        {
            Console.WriteLine($"refused, missing {e.Missing}");
        }
        foreach (var line in ann.History) Console.WriteLine(line);
        Console.WriteLine(bob.History.Count);
    }
}
