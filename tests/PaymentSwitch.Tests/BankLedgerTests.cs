using Bank;

namespace PaymentSwitch.Tests;

public sealed class BankLedgerTests : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly BankLedger _bank;

    public BankLedgerTests()
    {
        _bank = new BankLedger(_folder.File("bank.db"));
        _bank.OpenAccount("ali", 1_000);
    }

    public void Dispose()
    {
        _bank.Dispose();
        _folder.Dispose();
    }

    [Fact]
    public void Repeated_debit_is_applied_once()
    {
        Assert.True(_bank.Debit("t1", "ali", 300).Accepted);
        Assert.True(_bank.Debit("t1", "ali", 300).Accepted);

        Assert.Equal(700, _bank.GetBalance("ali"));
        Assert.Equal(300, _bank.GetBalance(BankLedger.Settlement));
    }

    [Fact]
    public void Repeated_credit_is_applied_once()
    {
        _bank.Credit("t1", "ali", 300);
        _bank.Credit("t1", "ali", 300);

        Assert.Equal(1_300, _bank.GetBalance("ali"));
    }

    [Fact]
    public void Rejection_is_remembered_even_if_the_balance_grows()
    {
        Assert.Equal("insufficient_funds", _bank.Debit("t1", "ali", 5_000).Reason);
        _bank.Credit("t2", "ali", 10_000);

        Assert.False(_bank.Debit("t1", "ali", 5_000).Accepted);
        Assert.Equal(11_000, _bank.GetBalance("ali"));
    }

    [Fact]
    public void Repeated_reversal_refunds_once()
    {
        _bank.Debit("t1", "ali", 300);
        _bank.Reverse("t1");
        _bank.Reverse("t1");

        Assert.Equal(1_000, _bank.GetBalance("ali"));
        Assert.Equal(0, _bank.GetBalance(BankLedger.Settlement));
    }

    [Fact]
    public void Debit_that_arrives_after_its_reversal_is_blocked()
    {
        _bank.Reverse("t1");

        Assert.Equal("already_reversed", _bank.Debit("t1", "ali", 300).Reason);
        Assert.Equal(1_000, _bank.GetBalance("ali"));
    }

    [Fact]
    public void Reversing_a_rejected_debit_moves_nothing()
    {
        _bank.Debit("t1", "ali", 5_000);
        _bank.Reverse("t1");

        Assert.Equal(1_000, _bank.GetBalance("ali"));
    }

    [Fact]
    public void Reusing_an_id_with_another_amount_is_an_error()
    {
        _bank.Debit("t1", "ali", 300);

        Assert.Throws<OperationMismatchException>(() => _bank.Debit("t1", "ali", 301));
        Assert.Equal(700, _bank.GetBalance("ali"));
    }

    [Theory]
    [InlineData("nobody")]
    [InlineData(BankLedger.Vault)]
    [InlineData(BankLedger.Settlement)]
    public void Missing_and_internal_accounts_cannot_be_used(string account)
    {
        Assert.Equal("unknown_account", _bank.Debit("t1", account, 1).Reason);
        Assert.Equal("unknown_account", _bank.Credit("t1", account, 1).Reason);
    }

    [Fact]
    public void Concurrent_debits_never_overdraw()
    {
        var accepted = 0;
        Parallel.For(0, 50, i =>
        {
            if (_bank.Debit($"t{i}", "ali", 100).Accepted) Interlocked.Increment(ref accepted);
        });

        Assert.Equal(10, accepted);
        Assert.Equal(0, _bank.GetBalance("ali"));
    }
}
