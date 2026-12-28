# Showcase

One file, 23 claims: range and arithmetic postconditions, purity, zero allocations, exception freedom, loops, array writes, a `switch` over an enum and preconditions checked at each call.

One method is wrong. Can you spot it before reading on?

```csharp
using SharpProof.Attributes;

public static class MathRules
{
    [EnforcePure, ZeroAllocations, DoesNotThrow]
    public static int Clamp(int value, int low, int high)
    {
        Contract.Requires(low <= high);
        Contract.Ensures(Contract.Result<int>() >= low && Contract.Result<int>() <= high);
        Contract.Ensures(value < low || value > high || Contract.Result<int>() == value);
        if (value < low)
            return low;
        return value > high ? high : value;
    }

    public static int Midpoint(int low, int high)
    {
        Contract.Requires(0 <= low && low <= high);
        Contract.Ensures(Contract.Result<int>() >= low && Contract.Result<int>() <= high);
        return low + (high - low) / 2;
    }

    public static int CountUp(int n)
    {
        Contract.Requires(n >= 0);
        Contract.Ensures(Contract.Result<int>() == n);
        var i = 0;
        while (i < n)
            i++;
        return i;
    }

    [DoesNotThrow]
    public static int LastIndexOf([NonNull] int[] values, int wanted)
    {
        Contract.Ensures(Contract.Result<int>() >= -1);
        for (var i = values.Length - 1; i >= 0; i--)
        {
            if (values[i] == wanted)
                return i;
        }
        return -1;
    }
}

public static class Account
{
    public static bool CanWithdraw(long balance, long amount, bool frozen)
    {
        Contract.Ensures(!Contract.Result<bool>() || (!frozen && amount <= balance));
        return !frozen && amount > 0 && amount <= balance;
    }

    public static long Withdraw(long balance, long amount)
    {
        Contract.Requires(amount > 0 && amount <= balance);
        Contract.Ensures(Contract.Result<long>() >= 0 && Contract.Result<long>() < Contract.Old(balance));
        return balance - amount;
    }

    public static long WithdrawIfAllowed(long balance, long amount, bool frozen)
    {
        Contract.Requires(balance >= 0);
        Contract.Ensures(Contract.Result<long>() >= 0);
        return CanWithdraw(balance, amount, frozen) && amount > 0 && amount <= balance
            ? Withdraw(balance, amount)
            : balance;
    }
}

public enum Tier { Standard, Silver, Gold }

public static class Checkout
{
    // Loyalty credit, in cents.
    [EnforcePure, ZeroAllocations]
    public static int Credit(Tier tier, bool holiday)
    {
        Contract.Ensures(Contract.Result<int>() >= 0 && Contract.Result<int>() <= 2500);
        var credit = tier switch
        {
            Tier.Gold => 2000,
            Tier.Silver => 1000,
            _ => 0,
        };
        if (holiday)
            credit += 500;
        return credit;
    }

    // Is this total ever negative?
    public static long Total([InRange(0, 10000)] long price, [InRange(0, 100)] long quantity, Tier tier, bool holiday)
    {
        Contract.Ensures(Contract.Result<long>() >= 0 && Contract.Result<long>() <= 1000000);
        var subtotal = price * quantity;
        return subtotal - Credit(tier, holiday);
    }

    [DoesNotThrow]
    public static void Fill([NonNull] int[] buffer, int value)
    {
        for (var i = 0; i < buffer.Length; i++)
            buffer[i] = value;
    }

    public static int Stamp([NonNull] int[] buffer)
    {
        Contract.Requires(buffer.Length > 0);
        Contract.Ensures(Contract.Result<int>() == 7);
        buffer[0] = 7;
        return buffer[0];
    }

    public static int Largest(int a, int b, int c)
    {
        Contract.Ensures(Contract.Result<int>() >= a && Contract.Result<int>() >= b && Contract.Result<int>() >= c);
        Contract.Ensures(Contract.Result<int>() == a || Contract.Result<int>() == b || Contract.Result<int>() == c);
        var best = a;
        if (b > best)
            best = b;
        if (c > best)
            best = c;
        return best;
    }

    public static int Pipeline([InRange(-1000, 1000)] int x, [InRange(-1000, 1000)] int y, [InRange(-1000, 1000)] int z)
    {
        Contract.Ensures(Contract.Result<int>() >= 0 && Contract.Result<int>() <= 100);
        var top = Largest(x, y, z);
        return MathRules.Clamp(top, 0, 100);
    }
}
```

## What the build says

The build fails (help link and claim ID trimmed):

```text
Showcase.cs(94,9): error SP0051: Refuted postcondition of Checkout.Total. Counterexample: price = 1824, quantity = 0, tier = 1, holiday = false.
SharpProof results: run=Complete (None); selected callables=13, claims=23; Proven=22, Refuted=1, Unknown=0
```

An empty cart still gets the Silver member's loyalty credit, so the total is negative.

## The fix

Replace the last line of `Total`:

```diff
-        return subtotal - Credit(tier, holiday);
+        var credit = Credit(tier, holiday);
+        return subtotal > credit ? subtotal - credit : 0;
```

```text
SharpProof results: run=Complete (None); selected callables=13, claims=23; Proven=23, Refuted=0, Unknown=0
```

## Where it stops

Not every correct program is provable. When `Total` added `price` to `subtotal` in a loop instead of multiplying, the fixed version came back `Unknown (SolverIncomplete)`, which fails a strict build. See [Unknown reasons](unknown-reasons.md) and [coverage and limits](coverage-and-limits.md).

## Run it

Save the code as `Showcase.cs` in a project that [references SharpProof](getting-started.md), then run `dotnet build -c Release`. Counterexample values can differ between versions.
