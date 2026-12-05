using System.Text;
using Rigbay.Sunshine.Sun;

namespace Rigbay.Sunshine.Tests;

/// <summary>The real DPAPI store, in a temporary folder: the file is not readable text, comes back for the same Windows user, and goes away on Forget.</summary>
public sealed class CredentialStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rigbay-sunshine-cred-" + Guid.NewGuid().ToString("N"));
    private static readonly Credentials Sample = new("example-user", "example-password-not-real");

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void Nothing_is_stored_at_first()
    {
        var store = new DpapiCredentialStore(_dir);
        Assert.False(store.Exists);
        Assert.Null(store.Load());
    }

    [Fact]
    public void Saved_credentials_come_back_and_the_file_holds_neither_name_nor_password_in_the_clear()
    {
        var store = new DpapiCredentialStore(_dir);
        store.Save(Sample);
        Assert.True(store.Exists);
        Assert.Equal(Sample, new DpapiCredentialStore(_dir).Load());

        var file = Assert.Single(Directory.GetFiles(_dir));
        Assert.Equal("credentials.dat", Path.GetFileName(file));
        var bytes = File.ReadAllBytes(file);
        foreach (var secret in new[] { Sample.Password, Sample.User })
        {
            Assert.False(Contains(bytes, Encoding.UTF8.GetBytes(secret)), "UTF-8 text of " + secret.Length + " characters is in the file");
            Assert.False(Contains(bytes, Encoding.Unicode.GetBytes(secret)), "UTF-16 text of " + secret.Length + " characters is in the file");
        }
    }

    [Fact]
    public void Saving_again_replaces_and_leaves_no_temporary_file()
    {
        var store = new DpapiCredentialStore(_dir);
        store.Save(Sample);
        store.Save(new Credentials("example-user", "another-example"));
        Assert.Equal("another-example", store.Load()!.Password);
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public void Forget_removes_the_file_and_is_harmless_when_there_is_none()
    {
        var store = new DpapiCredentialStore(_dir);
        store.Forget();
        store.Save(Sample);
        store.Forget();
        Assert.False(store.Exists);
        Assert.Null(store.Load());
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void A_damaged_file_loads_as_nothing_and_does_not_throw()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, "credentials.dat"), new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
        var store = new DpapiCredentialStore(_dir);
        Assert.True(store.Exists);
        Assert.Null(store.Load());
    }

    [Fact]
    public void Plain_json_in_the_place_of_the_file_is_not_accepted()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "credentials.dat"), "{\"u\":\"a\",\"p\":\"b\"}");
        Assert.Null(new DpapiCredentialStore(_dir).Load());
    }

    [Fact]
    public void The_credentials_object_prints_nothing_of_itself()
    {
        Assert.DoesNotContain(Sample.Password, Sample.ToString());
        Assert.DoesNotContain(Sample.User, Sample.ToString());
    }

    private static bool Contains(byte[] haystack, byte[] needle) => haystack.AsSpan().IndexOf(needle) >= 0;
}
