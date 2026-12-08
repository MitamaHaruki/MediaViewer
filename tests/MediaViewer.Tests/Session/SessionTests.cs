using System.Net;
using System.Security.Cryptography;
using MediaViewer.Core.Session;

namespace MediaViewer.Tests.Session;

/// <summary>セッション（仕様決定事項 D30）：接続の確かめ・暗号化・ファイルの送受信・切断を、同じ PC の中（ループバック）で確かめる。</summary>
[TestClass]
public sealed class SessionTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private string _dir = null!;

    [TestInitialize]
    public void Init()
    {
        _dir = Path.Combine(Path.GetTempPath(), "MediaViewerTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private sealed class Pair : IAsyncDisposable
    {
        public required SessionHost Host { get; init; }
        public required SessionConnection HostSide { get; init; }
        public required SessionConnection GuestSide { get; init; }

        public async ValueTask DisposeAsync()
        {
            await GuestSide.DisposeAsync();
            await HostSide.DisposeAsync();
            Host.Dispose();
        }
    }

    private static async Task<Pair> ConnectAsync(string password = "pass1234")
    {
        var host = SessionHost.Start(IPAddress.Loopback, 0);
        await host.SetPasswordAsync(password);
        var accept = host.AcceptAsync(_ => true, CancellationToken.None);
        var guest = await SessionClient.ConnectAsync(new IPEndPoint(IPAddress.Loopback, host.Port), SessionSecretKind.Password, password, CancellationToken.None).WaitAsync(Wait);
        var hostSide = await accept.WaitAsync(Wait);
        return new Pair { Host = host, HostSide = hostSide, GuestSide = guest };
    }

    private string MakeFile(string name, int size)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(size));
        return path;
    }

    /// <summary>届いたファイルを受け取り用のフォルダへ写して「保存した」と答える。</summary>
    private Func<IncomingFile, Task<FileTransferResult>> SaveTo(string folder, List<IncomingFile> log)
    {
        Directory.CreateDirectory(folder);
        return file =>
        {
            lock (log) log.Add(file);
            File.Copy(file.TempPath, Path.Combine(folder, file.Name));
            return Task.FromResult(FileTransferResult.Saved);
        };
    }

    // ---- 招待・アドレス・名前 ----

    [TestMethod]
    public void 招待はQRコードの文字に書いて読み戻せる()
    {
        var invite = new SessionInvite(SessionInvite.NewCode(), 52531, [IPAddress.Parse("192.168.1.10"), IPAddress.Parse("10.0.0.5")]);
        var text = invite.Format();
        StringAssert.StartsWith(text, "MVS1/");
        Assert.IsTrue(SessionInvite.TryParse(text, out var parsed));
        Assert.AreEqual(invite.Code, parsed.Code);
        Assert.AreEqual(52531, parsed.Port);
        CollectionAssert.AreEqual(invite.Addresses.ToList(), parsed.Addresses.ToList());
        // QR コードの英数字モードで書ける文字だけ
        Assert.IsTrue(text.All(c => char.IsAsciiDigit(c) || char.IsAsciiLetterUpper(c) || "/+.".Contains(c)), text);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("https://example.com/")]
    [DataRow("MVS1/0123/52530/192.168.1.10")]
    [DataRow("MVS1/0123456789abcdef0123456789abcdef/52530/192.168.1.10")]
    [DataRow("MVS1/0123456789ABCDEF0123456789ABCDEF/0/192.168.1.10")]
    [DataRow("MVS1/0123456789ABCDEF0123456789ABCDEF/70000/192.168.1.10")]
    [DataRow("MVS1/0123456789ABCDEF0123456789ABCDEF/52530/")]
    [DataRow("MVS1/0123456789ABCDEF0123456789ABCDEF/52530/1")]
    [DataRow("MVS1/0123456789ABCDEF0123456789ABCDEF/52530/192.168.1.300")]
    [DataRow("MVS1/0123456789ABCDEF0123456789ABCDEF/52530/192.168.1.10/extra")]
    [DataRow("MVS2/0123456789ABCDEF0123456789ABCDEF/52530/192.168.1.10")]
    public void 壊れた招待やほかのQRコードは受け付けない(string? text)
    {
        Assert.IsFalse(SessionInvite.TryParse(text, out _));
    }

    [TestMethod]
    [DataRow("192.168.1.10", "192.168.1.10", SessionDefaults.Port)]
    [DataRow(" 192.168.1.10 ", "192.168.1.10", SessionDefaults.Port)]
    [DataRow("192.168.1.10:6000", "192.168.1.10", 6000)]
    [DataRow("127.0.0.1:52531", "127.0.0.1", 52531)]
    public void ホストのアドレスはポート番号を省ける(string text, string address, int port)
    {
        Assert.IsTrue(SessionAddress.TryParse(text, out var endpoint));
        Assert.AreEqual(IPAddress.Parse(address), endpoint.Address);
        Assert.AreEqual(port, endpoint.Port);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("1")]
    [DataRow("abc")]
    [DataRow("256.1.1.1")]
    [DataRow("1.2.3.4:0")]
    [DataRow("1.2.3.4:70000")]
    [DataRow("1.2.3.4:")]
    [DataRow("::1")]
    [DataRow("example.com")]
    public void 正しくないアドレスは受け付けない(string text)
    {
        Assert.IsFalse(SessionAddress.TryParse(text, out _));
    }

    [TestMethod]
    public void 同じネットワークかどうかはサブネットで決める()
    {
        var locals = new[] { new LocalAddress(IPAddress.Parse("192.168.1.10"), 24) };
        Assert.IsTrue(LocalNetwork.IsSameNetwork(IPAddress.Parse("192.168.1.200"), locals));
        Assert.IsFalse(LocalNetwork.IsSameNetwork(IPAddress.Parse("192.168.2.200"), locals));
        Assert.IsFalse(LocalNetwork.IsSameNetwork(IPAddress.Parse("8.8.8.8"), locals));
        Assert.IsTrue(LocalNetwork.IsSameNetwork(IPAddress.Loopback, locals), "同じ PC の中はつなげる");
        Assert.IsTrue(LocalNetwork.IsSameNetwork(IPAddress.Parse("::ffff:192.168.1.5"), locals));
        Assert.IsFalse(LocalNetwork.IsSameNetwork(IPAddress.Parse("10.0.0.1"), []));
        var wide = new[] { new LocalAddress(IPAddress.Parse("10.1.2.3"), 8) };
        Assert.IsTrue(LocalNetwork.IsSameNetwork(IPAddress.Parse("10.200.0.1"), wide));
    }

    [TestMethod]
    public void この_PC_のアドレスにはループバックと仮のアドレスを含めない()
    {
        var addresses = LocalNetwork.GetAddresses();
        foreach (var a in addresses)
        {
            Assert.AreEqual(System.Net.Sockets.AddressFamily.InterNetwork, a.Address.AddressFamily);
            Assert.IsFalse(IPAddress.IsLoopback(a.Address), a.Address.ToString());
            Assert.IsFalse(a.Address.GetAddressBytes() is [169, 254, _, _], $"仮のアドレス：{a.Address}");
            Assert.IsTrue(a.PrefixLength is > 0 and <= 32, $"{a.Address}/{a.PrefixLength}");
            Assert.IsTrue(LocalNetwork.IsSameNetwork(a.Address, addresses), "自分のアドレスは同じネットワーク");
        }
    }

    [TestMethod]
    [DataRow("photo.jpg", "photo.jpg")]
    [DataRow("../../Windows/evil.jpg", "evil.jpg")]
    [DataRow("C:\\Users\\a\\x.png", "x.png")]
    [DataRow("a<b>:c?.png", "a_b__c_.png")]
    [DataRow("CON.jpg", "_CON.jpg")]
    [DataRow("", "受信したファイル")]
    [DataRow(".jpg", "受信したファイル.jpg")]
    [DataRow("movie.mp4. . ", "movie.mp4")]
    public void 届いたファイル名は安全な名前にする(string name, string expected)
    {
        Assert.AreEqual(expected, SessionFileNames.Sanitize(name));
    }

    [TestMethod]
    public void 長すぎるファイル名は拡張子を残して縮める()
    {
        var name = SessionFileNames.Sanitize(new string('あ', 400) + ".jpeg");
        Assert.IsTrue(name.Length <= 150, name);
        StringAssert.EndsWith(name, ".jpeg");
    }

    // ---- パスワードの自動生成 ----

    [TestMethod]
    public void 自動生成のパスワードは見間違えにくい文字の8文字()
    {
        for (var i = 0; i < 200; i++)
        {
            var password = SessionPassword.Generate();
            Assert.AreEqual(SessionPassword.Length, password.Length);
            Assert.IsTrue(password.Length >= SessionDefaults.MinPasswordLength, password);
            Assert.IsTrue(password.All(SessionPassword.Characters.Contains), password);
            Assert.IsFalse(password.Any("0o1li".Contains), password);
        }
    }

    [TestMethod]
    public void 自動生成のパスワードは毎回変わり文字が偏らない()
    {
        var passwords = Enumerable.Range(0, 1000).Select(_ => SessionPassword.Generate()).ToList();
        Assert.AreEqual(passwords.Count, passwords.Distinct().Count());
        // 8,000 文字のうち、どの文字も 1 回は出る（31 種類。どれかが出ない見込みは 1 兆分の 1 より小さい）
        var used = passwords.SelectMany(p => p).Distinct().Count();
        Assert.AreEqual(SessionPassword.Characters.Length, used);
    }

    [TestMethod]
    public async Task 自動生成のパスワードでゲストがつながる()
    {
        var password = SessionPassword.Generate();
        using var host = SessionHost.Start(IPAddress.Loopback, 0);
        await host.SetPasswordAsync(password);
        var accept = host.AcceptAsync(_ => true, CancellationToken.None);
        await using var guest = await SessionClient.ConnectAsync(new IPEndPoint(IPAddress.Loopback, host.Port), SessionSecretKind.Password, password, CancellationToken.None).WaitAsync(Wait);
        await using var hostSide = await accept.WaitAsync(Wait);
        Assert.IsTrue(guest.IsOpen && hostSide.IsOpen);
    }

    // ---- QR コード ----

    [TestMethod]
    public void QRコードは作って読み戻せる()
    {
        var text = new SessionInvite(SessionInvite.NewCode(), SessionDefaults.Port, [IPAddress.Parse("192.168.10.23")]).Format();
        var modules = SessionQrCode.Encode(text);
        var (pixels, size) = SessionQrCode.RenderBgra(modules, 4);
        Assert.AreEqual((modules.GetLength(0) + SessionQrCode.QuietZone * 2) * 4, size);
        Assert.AreEqual(text, SessionQrCode.Decode(pixels, size, size));
    }

    [TestMethod]
    public void カメラの画像のように周りに物があっても読める()
    {
        var text = new SessionInvite(SessionInvite.NewCode(), SessionDefaults.Port, [IPAddress.Parse("192.168.10.23")]).Format();
        var (qr, size) = SessionQrCode.RenderBgra(SessionQrCode.Encode(text), 5);
        const int width = 640, height = 480;
        var frame = new byte[width * height * 4];
        var random = new Random(7);
        for (var i = 0; i < frame.Length; i += 4)
        {
            var v = (byte)random.Next(60, 200);
            frame[i] = v;
            frame[i + 1] = (byte)(v / 2);
            frame[i + 2] = v;
            frame[i + 3] = 255;
        }
        // 少し暗く、濃淡を付けて真ん中から外れた所に置く
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var src = (y * size + x) * 4;
                var dst = ((y + 120) * width + x + 200) * 4;
                for (var c = 0; c < 3; c++) frame[dst + c] = (byte)(qr[src + c] * 0.7 + 20);
            }
        }
        Assert.AreEqual(text, SessionQrCode.Decode(frame, width, height));
        Assert.IsNull(SessionQrCode.Decode(new byte[width * height * 4], width, height), "QR コードがなければ null");
    }

    // ---- 接続 ----

    [TestMethod]
    public async Task パスワードが合えばつながりファイルを双方向に送れる()
    {
        await using var pair = await ConnectAsync();
        var hostLog = new List<IncomingFile>();
        var guestLog = new List<IncomingFile>();
        pair.HostSide.FileReceived = SaveTo(Path.Combine(_dir, "host-in"), hostLog);
        pair.GuestSide.FileReceived = SaveTo(Path.Combine(_dir, "guest-in"), guestLog);
        pair.HostSide.Start();
        pair.GuestSide.Start();
        Assert.AreEqual(SessionRole.Host, pair.HostSide.Role);
        Assert.AreEqual(SessionRole.Guest, pair.GuestSide.Role);

        // 塊の大きさ（64KiB）をまたぐ大きさと、空のファイル
        var big = MakeFile("big.png", 300_000);
        var empty = MakeFile("empty.mp3", 0);
        long lastProgress = -1;
        var progress = new Progress<long>(v => lastProgress = v);
        Assert.AreEqual(FileTransferResult.Saved, await pair.GuestSide.SendFileAsync(big, 1, 2, progress).WaitAsync(Wait));
        Assert.AreEqual(FileTransferResult.Saved, await pair.GuestSide.SendFileAsync(empty, 2, 2).WaitAsync(Wait));
        CollectionAssert.AreEqual(File.ReadAllBytes(big), File.ReadAllBytes(Path.Combine(_dir, "host-in", "big.png")));
        Assert.AreEqual(0, new FileInfo(Path.Combine(_dir, "host-in", "empty.mp3")).Length);
        Assert.AreEqual(2, hostLog.Count);
        Assert.AreEqual((1, 2, 300_000L), (hostLog[0].Index, hostLog[0].Count, hostLog[0].Size));
        Assert.AreEqual((2, 2), (hostLog[1].Index, hostLog[1].Count));

        var video = MakeFile("clip.mp4", 70_000);
        Assert.AreEqual(FileTransferResult.Saved, await pair.HostSide.SendFileAsync(video, 1, 1).WaitAsync(Wait));
        CollectionAssert.AreEqual(File.ReadAllBytes(video), File.ReadAllBytes(Path.Combine(_dir, "guest-in", "clip.mp4")));
        Assert.IsFalse(File.Exists(hostLog[0].TempPath), "一時ファイルは保存の後に消す");
        await Task.Delay(100);
        Assert.AreEqual(300_000, lastProgress);
    }

    [TestMethod]
    public async Task 保存をやめたら相手に伝わり一時ファイルも消える()
    {
        await using var pair = await ConnectAsync();
        IncomingFile? seen = null;
        pair.HostSide.FileReceived = file =>
        {
            seen = file;
            Assert.IsTrue(File.Exists(file.TempPath));
            return Task.FromResult(FileTransferResult.Skipped);
        };
        pair.HostSide.Start();
        pair.GuestSide.Start();
        Assert.AreEqual(FileTransferResult.Skipped, await pair.GuestSide.SendFileAsync(MakeFile("a.jpg", 1000), 1, 1).WaitAsync(Wait));
        Assert.IsNotNull(seen);
        Assert.IsFalse(File.Exists(seen.TempPath));
    }

    [TestMethod]
    public async Task 対応していない種類のファイルは受け取らない()
    {
        await using var pair = await ConnectAsync();
        var called = false;
        string? rejected = null;
        pair.HostSide.FileReceived = _ =>
        {
            called = true;
            return Task.FromResult(FileTransferResult.Saved);
        };
        pair.HostSide.FileRejected += (_, name) => rejected = name;
        pair.HostSide.Start();
        pair.GuestSide.Start();
        Assert.AreEqual(FileTransferResult.Rejected, await pair.GuestSide.SendFileAsync(MakeFile("tool.exe", 2000), 1, 1).WaitAsync(Wait));
        Assert.IsFalse(called);
        Assert.AreEqual("tool.exe", rejected);
        // そのあとも続けて使える
        pair.HostSide.FileReceived = _ => Task.FromResult(FileTransferResult.Saved);
        Assert.AreEqual(FileTransferResult.Saved, await pair.GuestSide.SendFileAsync(MakeFile("ok.webp", 10), 1, 1).WaitAsync(Wait));
    }

    [TestMethod]
    public async Task 保存先を選んでいる間は次のファイルを送らない()
    {
        await using var pair = await ConnectAsync();
        var gate = new TaskCompletionSource<FileTransferResult>();
        var count = 0;
        pair.HostSide.FileReceived = _ =>
        {
            Interlocked.Increment(ref count);
            return gate.Task;
        };
        pair.HostSide.Start();
        pair.GuestSide.Start();
        var first = pair.GuestSide.SendFileAsync(MakeFile("1.png", 100), 1, 2);
        await Task.Delay(300);
        Assert.IsFalse(first.IsCompleted, "相手が保存先を決めるまで待つ");
        Assert.AreEqual(1, count);
        gate.SetResult(FileTransferResult.Saved);
        Assert.AreEqual(FileTransferResult.Saved, await first.WaitAsync(Wait));
        pair.HostSide.FileReceived = _ =>
        {
            Interlocked.Increment(ref count);
            return Task.FromResult(FileTransferResult.Saved);
        };
        Assert.AreEqual(FileTransferResult.Saved, await pair.GuestSide.SendFileAsync(MakeFile("2.png", 100), 2, 2).WaitAsync(Wait));
        Assert.AreEqual(2, count);
    }

    [TestMethod]
    public async Task パスワードが違えば断りホストは待ち続ける()
    {
        using var host = SessionHost.Start(IPAddress.Loopback, 0);
        await host.SetPasswordAsync("right-pass");
        var accept = host.AcceptAsync(_ => true, CancellationToken.None);
        var endpoint = new IPEndPoint(IPAddress.Loopback, host.Port);
        var error = await Assert.ThrowsExactlyAsync<SessionConnectException>(
            () => SessionClient.ConnectAsync(endpoint, SessionSecretKind.Password, "wrong-pass", CancellationToken.None).WaitAsync(Wait));
        Assert.AreEqual(SessionConnectError.WrongSecret, error.Error);
        Assert.IsFalse(accept.IsCompleted);
        await using var guest = await SessionClient.ConnectAsync(endpoint, SessionSecretKind.Password, "right-pass", CancellationToken.None).WaitAsync(Wait);
        await using var hostSide = await accept.WaitAsync(Wait);
        Assert.IsTrue(hostSide.IsOpen);
    }

    [TestMethod]
    public async Task QRコードの接続コードでつながり作り直すと前のコードは使えない()
    {
        using var host = SessionHost.Start(IPAddress.Loopback, 0);
        await host.SetPasswordAsync("pass1234");
        var old = await host.CreateInviteAsync([IPAddress.Loopback]);
        var current = await host.CreateInviteAsync([IPAddress.Loopback]);
        Assert.AreNotEqual(old.Code, current.Code);
        Assert.AreEqual(host.Port, current.Port);
        var accept = host.AcceptAsync(_ => true, CancellationToken.None);
        var endpoint = new IPEndPoint(IPAddress.Loopback, host.Port);
        var error = await Assert.ThrowsExactlyAsync<SessionConnectException>(
            () => SessionClient.ConnectAsync(endpoint, SessionSecretKind.InviteCode, old.Code, CancellationToken.None).WaitAsync(Wait));
        Assert.AreEqual(SessionConnectError.WrongSecret, error.Error);
        // パスワードを接続コードとして使っても通らない（種類も確かめる）
        error = await Assert.ThrowsExactlyAsync<SessionConnectException>(
            () => SessionClient.ConnectAsync(endpoint, SessionSecretKind.InviteCode, "pass1234", CancellationToken.None).WaitAsync(Wait));
        Assert.AreEqual(SessionConnectError.WrongSecret, error.Error);
        await using var guest = await SessionClient.ConnectAsync(endpoint, SessionSecretKind.InviteCode, current.Code, CancellationToken.None).WaitAsync(Wait);
        await using var hostSide = await accept.WaitAsync(Wait);
        Assert.IsNull(host.InviteCode, "接続コードは 1 回限り");
    }

    [TestMethod]
    public async Task 同じネットワークの外からの接続は確かめる前に切る()
    {
        using var host = SessionHost.Start(IPAddress.Loopback, 0);
        await host.SetPasswordAsync("pass1234");
        using var cts = new CancellationTokenSource();
        var accept = host.AcceptAsync(_ => false, cts.Token);
        var error = await Assert.ThrowsExactlyAsync<SessionConnectException>(
            () => SessionClient.ConnectAsync(new IPEndPoint(IPAddress.Loopback, host.Port), SessionSecretKind.Password, "pass1234", CancellationToken.None).WaitAsync(Wait));
        Assert.AreEqual(SessionConnectError.Unreachable, error.Error);
        Assert.IsFalse(accept.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => accept);
    }

    [TestMethod]
    public async Task 受付していなければ届かないと分かる()
    {
        int port;
        using (var host = SessionHost.Start(IPAddress.Loopback, 0)) port = host.Port;
        var error = await Assert.ThrowsExactlyAsync<SessionConnectException>(
            () => SessionClient.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), SessionSecretKind.Password, "pass1234", CancellationToken.None).WaitAsync(Wait));
        Assert.AreEqual(SessionConnectError.Unreachable, error.Error);
    }

    [TestMethod]
    public void 既定のポートが使われていれば次の番号で受け付ける()
    {
        // Windows が一時的に使う範囲（49152～）の外で、空いている番号を見つけてふさぐ
        SessionHost? first = null;
        for (var port = 30000 + Random.Shared.Next(10000); first is null; port += 17)
        {
            try { first = SessionHost.Start(IPAddress.Loopback, port, 1); } catch (SessionStartException) { }
        }
        using (first)
        {
            using var second = SessionHost.Start(IPAddress.Loopback, first.Port, 10);
            Assert.AreNotEqual(first.Port, second.Port);
            Assert.IsTrue(second.Port > first.Port && second.Port < first.Port + 10);
        }
    }

    [TestMethod]
    public void アドレスの表示は既定のポートなら番号を付けない()
    {
        Assert.AreEqual("192.168.1.10", SessionAddress.Display(IPAddress.Parse("192.168.1.10"), SessionDefaults.Port));
        Assert.AreEqual("192.168.1.10:6000", SessionAddress.Display(IPAddress.Parse("192.168.1.10"), 6000));
    }

    // ---- 切断 ----

    [TestMethod]
    public async Task ホストが切断するとゲストに相手からの切断として伝わる()
    {
        await using var pair = await ConnectAsync();
        var ended = new TaskCompletionSource<SessionEndReason>();
        var hostEnded = false;
        pair.GuestSide.Ended += (_, reason) => ended.TrySetResult(reason);
        pair.HostSide.Ended += (_, _) => hostEnded = true;
        pair.HostSide.Start();
        pair.GuestSide.Start();
        await pair.HostSide.CloseAsync();
        Assert.AreEqual(SessionEndReason.PeerEnded, await ended.Task.WaitAsync(Wait));
        Assert.IsFalse(pair.GuestSide.IsOpen);
        Assert.IsFalse(hostEnded, "自分から切断したときは知らせない");
        await Assert.ThrowsExactlyAsync<SessionClosedException>(() => pair.GuestSide.SendFileAsync(MakeFile("x.png", 10), 1, 1));
    }

    [TestMethod]
    public async Task ゲストが切断するとホストにも伝わる()
    {
        await using var pair = await ConnectAsync();
        var ended = new TaskCompletionSource<SessionEndReason>();
        pair.HostSide.Ended += (_, reason) => ended.TrySetResult(reason);
        pair.HostSide.Start();
        pair.GuestSide.Start();
        await pair.GuestSide.CloseAsync();
        Assert.AreEqual(SessionEndReason.PeerEnded, await ended.Task.WaitAsync(Wait));
    }

    [TestMethod]
    public async Task 保存先を選んでいる間に切れても送る側は待ち続けない()
    {
        await using var pair = await ConnectAsync();
        var gate = new TaskCompletionSource<FileTransferResult>();
        pair.HostSide.FileReceived = _ => gate.Task;
        pair.HostSide.Start();
        pair.GuestSide.Start();
        var sending = pair.GuestSide.SendFileAsync(MakeFile("1.png", 100), 1, 1);
        await Task.Delay(200);
        await pair.HostSide.CloseAsync();
        await Assert.ThrowsExactlyAsync<SessionClosedException>(() => sending.WaitAsync(Wait));
        gate.SetResult(FileTransferResult.Saved);
    }

    // ---- 暗号化 ----

    [TestMethod]
    public async Task 書き換えられた中身は受け付けない()
    {
        var key1 = RandomNumberGenerator.GetBytes(32);
        var key2 = RandomNumberGenerator.GetBytes(32);
        var wire = new MemoryStream();
        var writer = new FrameStream(wire);
        writer.EnableEncryption(key1, key2);
        await writer.WriteAsync(new byte[] { 0x10, 1, 2, 3 });
        await writer.WriteAsync(new byte[] { 0x10, 4, 5, 6 });
        var bytes = wire.ToArray();

        var reader = new FrameStream(new MemoryStream(bytes));
        reader.EnableEncryption(key2, key1);
        CollectionAssert.AreEqual(new byte[] { 0x10, 1, 2, 3 }, await reader.ReadAsync());
        CollectionAssert.AreEqual(new byte[] { 0x10, 4, 5, 6 }, await reader.ReadAsync());
        Assert.IsNull(await reader.ReadAsync());

        var tampered = (byte[])bytes.Clone();
        tampered[6] ^= 0x01;
        reader = new FrameStream(new MemoryStream(tampered));
        reader.EnableEncryption(key2, key1);
        await Assert.ThrowsExactlyAsync<SessionProtocolException>(() => reader.ReadAsync());

        // 塊の順番を入れ替えても見つける
        var half = bytes.Length / 2;
        var swapped = bytes[half..].Concat(bytes[..half]).ToArray();
        reader = new FrameStream(new MemoryStream(swapped));
        reader.EnableEncryption(key2, key1);
        await Assert.ThrowsExactlyAsync<SessionProtocolException>(() => reader.ReadAsync());
    }

    [TestMethod]
    public async Task 大きすぎる塊は読まずに断る()
    {
        var reader = new FrameStream(new MemoryStream([0x7F, 0xFF, 0xFF, 0xFF, 1, 2, 3]));
        await Assert.ThrowsExactlyAsync<SessionProtocolException>(() => reader.ReadAsync());
    }
}
