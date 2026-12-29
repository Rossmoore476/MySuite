using MySuite.Core;

namespace MySuite.Storage;

public sealed class AccountStore(Database database)
{
    public IReadOnlyList<Account> List() => database.Read(tx => tx.Query(
        "SELECT id, email, name, picture_url, status FROM accounts ORDER BY email",
        r => new Account(new(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetNullableString(3),
            Enum.Parse<AccountStatus>(r.GetString(4)))));

    /// <summary>Adds an account, or updates its details after signing in again.</summary>
    public void Save(Account account) => database.Write(tx => tx.Execute("""
        INSERT INTO accounts(id, email, name, picture_url, status) VALUES($id, $email, $name, $picture, $status)
        ON CONFLICT(id) DO UPDATE SET email = excluded.email, name = excluded.name,
            picture_url = excluded.picture_url, status = excluded.status
        """,
        ("$id", account.Id.Value), ("$email", account.Email), ("$name", account.Name),
        ("$picture", account.PictureUrl), ("$status", account.Status.ToString())));

    public void SetStatus(AccountId id, AccountStatus status) => database.Write(tx => tx.Execute(
        "UPDATE accounts SET status = $status WHERE id = $id", ("$status", status.ToString()), ("$id", id.Value)));

    /// <summary>Deletes the account and, by cascade, everything stored for it.</summary>
    public void Remove(AccountId id) => database.Write(tx => tx.Execute(
        "DELETE FROM accounts WHERE id = $id", ("$id", id.Value)));
}
