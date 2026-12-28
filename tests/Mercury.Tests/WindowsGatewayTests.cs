using System.Text;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class WindowsGatewayTests
{
    [Theory]
    [InlineData(@"C:\Users\Michael\AppData\Local\hermes")]
    [InlineData(@"C:\Users\Michael\AppData\Local\hermes\")]
    [InlineData(@"c:\users\michael\appdata\local\HERMES")]
    [InlineData("C:/Users/Michael/AppData/Local/hermes")]
    public void Given_a_windows_hermes_home_When_naming_its_control_pipe_Then_it_matches_the_name_hermes_listens_on(string home)
    {
        // Given: the name Hermes's control_socket.windows_pipe_name gives this home, taken from a live gateway.
        const string hermesName = "hermes-gateway-395c89ef37658f6f";

        // When
        var name = LocalTicketMinter.WindowsPipeName(home);

        // Then
        Assert.Equal(hermesName, name);
    }

    [Fact]
    public void Given_two_different_homes_When_naming_their_control_pipes_Then_the_names_differ()
    {
        // Given
        const string main = @"C:\Users\Michael\AppData\Local\hermes";
        const string profile = @"C:\Users\Michael\AppData\Local\hermes\profiles\coder";

        // When
        var names = (LocalTicketMinter.WindowsPipeName(main), LocalTicketMinter.WindowsPipeName(profile));

        // Then
        Assert.NotEqual(names.Item1, names.Item2);
    }

    [Fact]
    public async Task Given_an_owner_that_answers_one_line_When_exchanging_Then_the_request_goes_out_as_one_line_and_the_first_reply_line_comes_back()
    {
        // Given
        var channel = new ScriptedChannel("{\"ok\":true}\n{\"stray\":1}\n");

        // When
        var reply = await LocalTicketMinter.ExchangeAsync(channel, "{\"verb\":\"session-ticket\"}", CancellationToken.None);

        // Then
        Assert.Equal(("{\"verb\":\"session-ticket\"}\n", "{\"ok\":true}"), (channel.Written, reply));
    }

    [Fact]
    public async Task Given_an_owner_that_answers_in_pieces_When_exchanging_Then_the_pieces_are_joined_into_one_line()
    {
        // Given
        var channel = new ScriptedChannel("{\"ok\":", "true}\n");

        // When
        var reply = await LocalTicketMinter.ExchangeAsync(channel, "{}", CancellationToken.None);

        // Then
        Assert.Equal("{\"ok\":true}", reply);
    }

    [Fact]
    public async Task Given_an_owner_that_hangs_up_without_a_full_line_When_exchanging_Then_it_is_refused()
    {
        // Given
        var channel = new ScriptedChannel("{\"ok\":tr");

        // When
        var error = await Record.ExceptionAsync(() => LocalTicketMinter.ExchangeAsync(channel, "{}", CancellationToken.None));

        // Then
        Assert.IsType<GatewayConnectException>(error);
    }

    [Theory]
    [InlineData(true, @"C:\Users\m\AppData\Local", null, @"C:\Users\m\AppData\Local\hermes")]
    [InlineData(true, null, null, @"C:\Users\m\AppData\Local\hermes")]
    [InlineData(true, "  ", null, @"C:\Users\m\AppData\Local\hermes")]
    [InlineData(true, @"D:\Data", "-dev", @"D:\Data\hermes-dev")]
    [InlineData(false, null, null, "/home/m/.hermes")]
    [InlineData(false, null, "-dev", "/home/m/.hermes-dev")]
    public void Given_no_HERMES_HOME_When_finding_the_default_home_Then_it_is_where_hermes_itself_puts_it(
        bool windows, string? localAppData, string? suffix, string expected)
    {
        // Given
        var env = new Dictionary<string, string?> { ["LOCALAPPDATA"] = localAppData, ["HERMES_DATA_DIR_SUFFIX"] = suffix };
        var userHome = windows ? @"C:\Users\m" : "/home/m";

        // When
        var home = HermesHome.For(windows, k => env.GetValueOrDefault(k), userHome);

        // Then
        Assert.Equal(Norm(expected), Norm(home));
    }

    // Path.Combine joins with the running OS's separator; the case is about which folder, not which slash.
    private static string Norm(string path) => path.Replace('\\', '/');

    /// <summary>A control channel that hands back the scripted reads in order and records what was written.</summary>
    private sealed class ScriptedChannel(params string[] reads) : Stream
    {
        private readonly Queue<byte[]> _reads = new(reads.Select(Encoding.UTF8.GetBytes));
        private readonly MemoryStream _written = new();

        public string Written => Encoding.UTF8.GetString(_written.ToArray());

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_reads.Count == 0) return 0;
            var next = _reads.Dequeue();
            next.CopyTo(buffer, offset);
            return next.Length;
        }

        public override void Write(byte[] buffer, int offset, int count) => _written.Write(buffer, offset, count);
        public override void Flush() { }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
