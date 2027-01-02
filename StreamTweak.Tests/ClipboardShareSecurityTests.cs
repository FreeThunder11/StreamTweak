using Xunit;

namespace StreamTweak.Tests;

public sealed class ClipboardShareSecurityTests
{
    [Fact]
    public void CloneKeyFor_IsIsolatedFromRotationAndEndZeroing()
    {
        bool prev = ClipboardShare.Enabled;
        ClipboardShare.Enabled = true;
        try
        {
            using var share = new ClipboardShare();
            string reply = share.HandleKey("client-1", key => Convert.ToBase64String(key));
            Assert.StartsWith("KEY ", reply);

            byte[]? inFlight = share.CloneKeyFor("client-1");
            Assert.NotNull(inFlight);
            byte[] original = (byte[])inFlight!.Clone();
            Assert.Contains(original, b => b != 0);

            // Rotating the client key zeros the old dictionary entry; inFlight must stay untouched.
            string rotated = share.HandleKey("client-1", key => Convert.ToBase64String(key));
            Assert.StartsWith("KEY ", rotated);
            Assert.Equal(original, inFlight);

            // Ending the session zeros the current key; inFlight must still stay untouched.
            Assert.Equal("OK", share.HandleEndAsync("client-1").GetAwaiter().GetResult());
            Assert.Equal(original, inFlight);
            Assert.Null(share.CloneKeyFor("client-1"));
        }
        finally
        {
            ClipboardShare.Enabled = prev;
        }
    }

    [Fact]
    public void Dispose_IsIdempotent_AndDoesNotHang()
    {
        var share = new ClipboardShare();
        share.Dispose();
        share.Dispose();
    }
}
