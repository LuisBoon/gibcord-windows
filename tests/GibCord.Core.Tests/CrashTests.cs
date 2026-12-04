namespace GibCord.Core.Tests;

/// <summary>
/// 6.10.2: raport awarii z Dziennika zdarzeń Windows — odczyt „Application Error” 1000 (pola z nazwami jak w Windows 11 i bez nazw jak w Windows 10)
/// i „.NET Runtime” 1026, wybór zdarzeń tego jednego uruchomienia, podpis do grupowania i dopiski o transmisji. Przykłady zmyślone (Jan).
/// </summary>
public sealed class CrashTests
{
    const string Ns = "http://schemas.microsoft.com/win/2004/08/events/event";

    static string AppError(string time, string module, string code, string offset, string pid, bool named = true, string app = "GibCord.exe", string modVer = "31.0.15.3623")
    {
        string[] names = ["AppName", "AppVersion", "AppTimeStamp", "ModuleName", "ModuleVersion", "ModuleTimeStamp", "ExceptionCode", "FaultingOffset", "ProcessId", "ProcessCreationTime", "AppPath", "ModulePath", "IntegratorReportId", "PackageFullName", "PackageRelativeAppId"];
        string[] vals = [app, "6.10.2.0", "67890abc", module, modVer, "64a1b2c3", code, offset, pid, "0x1db4f00aabbccdd", @"C:\Users\Jan\AppData\Local\GibCord\current\GibCord.exe",
            $@"C:\Windows\System32\DriverStore\FileRepository\nv_dispi.inf_amd64_1234\{module}", "3f1c0f5e-0000-4000-8000-000000000000", "", ""];
        var data = string.Concat(names.Select((n, i) => named ? $"<Data Name=\"{n}\">{vals[i]}</Data>" : $"<Data>{vals[i]}</Data>"));
        return $"""<Event xmlns="{Ns}"><System><Provider Name="Application Error" Guid="{"{a0e9b465-b939-57d7-b27d-95d8e925ff57}"}"/><EventID Qualifiers="0">1000</EventID><Version>0</Version><Level>2</Level><Task>100</Task><TimeCreated SystemTime="{time}"/><EventRecordID>4242</EventRecordID><Execution ProcessID="7777" ThreadID="1"/><Channel>Application</Channel><Computer>KOMPUTER-JANA</Computer></System><EventData>{data}</EventData></Event>""";
    }

    static string NetRuntime(string time, int pid, string text) =>
        $"""<Event xmlns="{Ns}"><System><Provider Name=".NET Runtime"/><EventID Qualifiers="0">1026</EventID><Level>2</Level><TimeCreated SystemTime="{time}"/><Execution ProcessID="{pid}" ThreadID="2"/><Channel>Application</Channel><Computer>KOMPUTER-JANA</Computer></System><EventData><Data>{System.Security.SecurityElement.Escape(text)}</Data></EventData></Event>""";

    const string Av1026 = """
        Application: GibCord.exe
        CoreCLR Version: 10.0.25.52411
        .NET Version: 10.0.0
        Description: The process was terminated due to an unhandled exception.
        Exception Info: exception code c0000005, exception address 00007FFB12345678
        Stack:
           at GibCord.App.CrashWatch.RtlFillMemory(IntPtr, UIntPtr, Byte)
           at GibCord.App.CrashWatch+<DemoTest>d__30.MoveNext()
        """;
    const string FailFast1026 = """
        Application: GibCord.exe
        CoreCLR Version: 10.0.25.52411
        .NET Version: 10.0.0
        Description: The application requested process termination through System.Environment.FailFast.
        Message: Próba awarii GibCorda (CI)
        Stack:
           at System.Environment.FailFast(System.Runtime.CompilerServices.StackCrawlMarkHandle, System.String)
           at System.Environment.FailFast(System.String)
           at GibCord.App.CrashWatch+<DemoTest>d__30.MoveNext()
        """;
    const string Managed1026 = """
        Application: GibCord.exe
        CoreCLR Version: 10.0.25.52411
        .NET Version: 10.0.0
        Description: The process was terminated due to an unhandled exception.
        Exception Info: System.InvalidOperationException: Kolekcja została zmieniona; operacja wyliczania może się nie wykonać.
           at System.Collections.Generic.List`1+Enumerator.MoveNextRare()
           at GibCord.App.Ui.ChatView.Rebuild() in C:\a\gibcord-windows\src\GibCord.App\Ui\ChatView.cs:line 412
        """;

    /// <summary>Prawdziwe zdarzenie z CI (Windows, .NET 10): zapis pod zły adres w funkcji natywnej wołanej z .NET — bez „Exception Info”.</summary>
    const string PInvoke1026 = """
        Application: GibCord.exe
        CoreCLR Version: 10.0.1526.53008
        .NET Version: 10.0.15
        Description: The process was terminated due to an unhandled exception.
        Stack:
           at GibCord.App.CrashWatch.RtlFillMemory(IntPtr, UIntPtr, Byte)
           at GibCord.App.CrashWatch+<DemoTest>d__32.MoveNext()
           at System.Threading.ExecutionContext.RunInternal(System.Threading.ExecutionContext, System.Threading.ContextCallback, System.Object)
           at Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext+<>c__DisplayClass2_0.<Post>b__0()
        """;
    static string NetEvent(int id, string time, int pid, string text) => NetRuntime(time, pid, text).Replace("<EventID Qualifiers=\"0\">1026</EventID>", $"<EventID Qualifiers=\"0\">{id}</EventID>");

    static readonly DateTimeOffset T0 = new(2026, 12, 4, 20, 0, 0, TimeSpan.Zero);
    static RunMarker Run(int pid = 8012, bool sending = true) => new()
    {
        Pid = pid, Start = T0.ToUnixTimeMilliseconds(), Version = "6.10.2", Voice = true, Sending = sending, Encoder = sending ? "karta" : null,
        EncoderImpl = sending ? "MF: NVIDIA H.264 Encoder MFT" : null, GpuVendor = sending ? "NVIDIA" : null, GpuName = sending ? "NVIDIA GeForce RTX 3060" : null,
        Driver = sending ? "31.0.15.3623" : null, Watching = 2,
    };

    [Fact]
    public void ZdarzenieAplikacjiZNazwamiIBez()
    {
        foreach (var named in new[] { true, false })
        {
            var e = CrashEvents.Parse(AppError("2026-12-04T20:15:31.1234567Z", "nvwgf2umx.dll", "c0000005", "00000000001a2b3c", "0x1f4c", named))!;
            Assert.NotNull(e);
            Assert.Equal(1000, e.Id);
            Assert.Equal("GibCord.exe", e.App);
            Assert.Equal(0x1f4c, e.Pid); // z danych zdarzenia, nie z Execution (to proces zgłaszania błędów Windows)
            Assert.Equal("nvwgf2umx.dll", e.Module);
            Assert.Equal("31.0.15.3623", e.ModuleVersion);
            Assert.Equal("c0000005", e.Code);
            Assert.Equal("0x00000000001a2b3c", e.Offset);
            Assert.EndsWith(@"nv_dispi.inf_amd64_1234\nvwgf2umx.dll", e.ModulePath);
            Assert.Equal(new DateTimeOffset(2026, 12, 4, 20, 15, 31, TimeSpan.Zero), e.Time.AddTicks(-(e.Time.Ticks % TimeSpan.TicksPerSecond)));
        }
        Assert.Equal("c0000409", CrashEvents.Parse(AppError("2026-12-04T20:15:31Z", "ucrtbase.dll", "0xC0000409", "0x5f2a", "1f4c"))!.Code);
        Assert.Equal("0x0000000000005f2a", CrashEvents.Parse(AppError("2026-12-04T20:15:31Z", "ucrtbase.dll", "0xC0000409", "0x5f2a", "1f4c"))!.Offset);
        var dec = CrashEvents.Parse(AppError("2026-12-04T20:15:31Z", "x.dll", "c0000005", "1", "8012"))!; // same cyfry: szesnastkowo albo dziesiętnie
        Assert.Equal(0x8012, dec.Pid);
        Assert.Equal(8012, dec.PidDec);
    }

    [Fact]
    public void ZdarzenieNetRuntime()
    {
        var e = CrashEvents.Parse(NetRuntime("2026-12-04T20:15:30Z", 8012, Av1026))!;
        Assert.Equal(1026, e.Id);
        Assert.Equal("GibCord.exe", e.App);
        Assert.Equal(8012, e.Pid); // .NET zapisuje zdarzenie z wnętrza procesu, który padł
        Assert.Contains("exception code c0000005", e.Text);
        Assert.Equal(("kod c0000005", "naruszenie dostępu do pamięci", "GibCord.App.CrashWatch.RtlFillMemory(IntPtr, UIntPtr, Byte)"), CrashEvents.NetInfo(Av1026));
        Assert.Equal(("FailFast", "Próba awarii GibCorda (CI)", "GibCord.App.CrashWatch+<DemoTest>d__30.MoveNext()"), CrashEvents.NetInfo(FailFast1026));
        var m = CrashEvents.NetInfo(Managed1026);
        Assert.Equal("System.InvalidOperationException", m.Type);
        Assert.StartsWith("Kolekcja została zmieniona", m.What);
        Assert.Equal("GibCord.App.Ui.ChatView.Rebuild()", m.Frame); // pierwsza ramka z GibCorda, bez ścieżki i numeru linii
        Assert.Equal("przepełnienie stosu", CrashEvents.NetInfo("Application: GibCord.exe\nDescription: The process was terminated due to stack overflow.\nStack overflow.\n   at GibCord.App.X.Y()").Type);
    }

    [Fact]
    public void InneZdarzeniaIZlyXml()
    {
        Assert.Null(CrashEvents.Parse("<to nie jest xml"));
        Assert.Null(CrashEvents.Parse($"""<Event xmlns="{Ns}"><System><Provider Name="Application Hang"/><EventID>1002</EventID></System></Event>"""));
        Assert.Null(CrashEvents.Parse($"""<Event xmlns="{Ns}"><System><Provider Name="Windows Error Reporting"/><EventID>1001</EventID></System></Event>"""));
        Assert.Null(CrashEvents.Parse($"""<Event xmlns="{Ns}"><System><Provider Name="Application Error"/><EventID>1026</EventID></System></Event>"""));
    }

    [Fact]
    public void TylkoTenProcesITenCzas()
    {
        var run = Run();
        var all = new[]
        {
            CrashEvents.Parse(AppError("2026-12-04T20:15:31Z", "nvwgf2umx.dll", "c0000005", "1a2b3c", "0x1f4c"))!,                     // ten proces (0x1f4c = 8012)
            CrashEvents.Parse(AppError("2026-12-04T20:15:31Z", "nvwgf2umx.dll", "c0000005", "1a2b3c", "0x1f4d"))!,                     // inny GibCord (np. druga kopia)
            CrashEvents.Parse(AppError("2026-12-04T20:15:31Z", "nvwgf2umx.dll", "c0000005", "1a2b3c", "0x1f4c", app: "Discord.exe"))!, // inny program
            CrashEvents.Parse(AppError("2026-12-04T19:00:00Z", "nvwgf2umx.dll", "c0000005", "1a2b3c", "0x1f4c"))!,                     // sprzed startu tego uruchomienia
            CrashEvents.Parse(NetRuntime("2026-12-04T20:15:30Z", 8012, Av1026))!,
            CrashEvents.Parse(NetRuntime("2026-12-04T20:15:30Z", 9999, FailFast1026))!,
        };
        var mine = CrashEvents.Mine(all, run.Pid, T0, T0.AddHours(2));
        Assert.Equal(2, mine.Count);
        Assert.Equal(1026, mine[0].Id); // po czasie
        Assert.Equal(1000, mine[1].Id);
        Assert.Empty(CrashEvents.Mine(all, run.Pid, T0.AddHours(3), T0.AddHours(4)));
    }

    [Fact]
    public void AwariaNatywnaSterownikaWTrakcieTransmisji()
    {
        var ev = CrashEvents.Parse(AppError("2026-12-04T20:42:00Z", "nvwgf2umx.dll", "c0000005", "00000000001a2b3c", "0x1f4c"))!;
        var r = CrashEvents.Describe([ev], Run(), ["NVIDIA GeForce RTX 3060 (sterownik 31.0.15.3623)"])!;
        Assert.Equal("nvwgf2umx.dll · c0000005", r.Signature);
        Assert.Equal("Awaria natywna: nvwgf2umx.dll 31.0.15.3623, kod 0xC0000005 (naruszenie dostępu do pamięci), przesunięcie 0x00000000001a2b3c", r.Message);
        Assert.Equal("nvwgf2umx.dll", r.Extra["modul"]);
        Assert.Equal("0xC0000005", r.Extra["kod"]);
        Assert.Equal(true, r.Extra["transmisja"]);
        Assert.Equal("karta", r.Extra["koder"]);
        Assert.Equal("31.0.15.3623", r.Extra["sterownik"]);
        Assert.Equal(2, r.Extra["ogladane"]);
        Assert.Equal("6.10.2", r.Extra["wersjaAwarii"]);
        Assert.Equal(42.0, r.Extra["dzialaloMin"]);
        Assert.Contains("W chwili awarii: transmisja ekranu — koder karta (MF: NVIDIA H.264 Encoder MFT), karta NVIDIA GeForce RTX 3060, sterownik 31.0.15.3623", r.Detail);
        Assert.Contains("Karty graficzne: NVIDIA GeForce RTX 3060 (sterownik 31.0.15.3623)", r.Detail);
        Assert.DoesNotContain("KOMPUTER-JANA", r.Detail); // nazwy komputera nie wysyłamy
        Assert.DoesNotContain(r.Extra.Values, v => v is null);
    }

    [Fact]
    public void AwariaBezTransmisjiNieMaPolKodera()
    {
        var ev = CrashEvents.Parse(AppError("2026-12-04T20:05:00Z", "livekit_ffi.dll", "c0000005", "abc", "0x1f4c", modVer: "0.0.0.0"))!;
        var r = CrashEvents.Describe([ev], Run(sending: false))!;
        Assert.Equal("livekit_ffi.dll · c0000005", r.Signature);
        Assert.Equal(false, r.Extra["transmisja"]);
        Assert.False(r.Extra.ContainsKey("koder"));
        Assert.Contains("W chwili awarii: bez transmisji", r.Detail);
    }

    [Fact]
    public void NaruszeniePamieciWolaneZNetMaPodpisModulu()
    {
        var events = new[] { CrashEvents.Parse(NetRuntime("2026-12-04T20:15:30Z", 8012, Av1026))!, CrashEvents.Parse(AppError("2026-12-04T20:15:31Z", "ntdll.dll", "c0000005", "a1b2", "0x1f4c", modVer: "10.0.26100.1"))! };
        var r = CrashEvents.Describe(events, Run())!;
        Assert.Equal("ntdll.dll · c0000005", r.Signature);
        Assert.Equal("GibCord.App.CrashWatch.RtlFillMemory(IntPtr, UIntPtr, Byte)", r.Extra["ramka"]);
        Assert.Contains(".NET Runtime 1026:", r.Detail);
    }

    [Fact]
    public void AwariaNetMaPodpisTypuIRamki()
    {
        var ff = CrashEvents.Describe([CrashEvents.Parse(NetRuntime("2026-12-04T20:15:30Z", 8012, FailFast1026))!, CrashEvents.Parse(AppError("2026-12-04T20:15:31Z", "coreclr.dll", "80131623", "1", "0x1f4c"))!], Run())!;
        Assert.Equal("FailFast @ GibCord.App.CrashWatch+<DemoTest>d__30.MoveNext()", ff.Signature);
        Assert.StartsWith("Awaria .NET: FailFast: Próba awarii GibCorda (CI) (moduł coreclr.dll, kod 0x80131623)", ff.Message);
        var ex = CrashEvents.Describe([CrashEvents.Parse(NetRuntime("2026-12-04T20:15:30Z", 8012, Managed1026))!, CrashEvents.Parse(AppError("2026-12-04T20:15:31Z", "KERNELBASE.dll", "e0434352", "1", "0x1f4c"))!], Run())!;
        Assert.Equal("System.InvalidOperationException @ GibCord.App.Ui.ChatView.Rebuild()", ex.Signature);
        var only = CrashEvents.Describe([CrashEvents.Parse(NetRuntime("2026-12-04T20:15:30Z", 8012, Managed1026))!], Run())!;
        Assert.Equal(ex.Signature, only.Signature);
        Assert.Null(CrashEvents.Describe([], Run()));
    }

    [Fact]
    public void JakWCiNaWindowsie()
    {
        // zapis pod zły adres w ntdll wołanej z .NET: Windows wskazuje coreclr.dll, ramka .NET mówi, skąd
        var av = CrashEvents.Describe([CrashEvents.Parse(AppError("2026-12-04T20:17:04Z", "coreclr.dll", "c0000005", "000000000035916f", "0x1CCC", modVer: "10.0.1526.53008"))!,
            CrashEvents.Parse(NetEvent(1026, "2026-12-04T20:17:04Z", 0x1CCC, PInvoke1026))!], Run(0x1CCC))!;
        Assert.Equal("kod c0000005 @ GibCord.App.CrashWatch.RtlFillMemory(IntPtr, UIntPtr, Byte)", av.Signature);
        Assert.Equal("Awaria w kodzie wołanym z .NET: kod c0000005: naruszenie dostępu do pamięci w GibCord.App.CrashWatch.RtlFillMemory(IntPtr, UIntPtr, Byte) (moduł coreclr.dll, kod 0xC0000005)", av.Message);
        Assert.Equal("coreclr.dll", av.Extra["modul"]);
        Assert.Contains(".NET Runtime 1026:", av.Detail);
        // FailFast: Windows zapisuje 1000 (GibCord.dll, 80131623) i .NET Runtime 1025
        var ff = CrashEvents.Parse(NetEvent(1025, "2026-12-04T20:17:37Z", 0x25D8, FailFast1026))!;
        Assert.Equal(1025, ff.Id);
        var r = CrashEvents.Describe(CrashEvents.Mine([CrashEvents.Parse(AppError("2026-12-04T20:17:37Z", "GibCord.dll", "80131623", "2a46d2", "0x25D8", modVer: "6.0.0.0"))!, ff], 0x25D8, T0, T0.AddHours(1)), Run(0x25D8))!;
        Assert.Equal("FailFast @ GibCord.App.CrashWatch+<DemoTest>d__30.MoveNext()", r.Signature);
        Assert.Contains(".NET Runtime 1025:", r.Detail);
        // bez 1025 (np. starszy Windows): dalej raport, podpis z modułu
        Assert.Equal("GibCord.dll · 80131623", CrashEvents.Describe([CrashEvents.Parse(AppError("2026-12-04T20:17:37Z", "GibCord.dll", "80131623", "2a46d2", "0x25D8"))!], Run(0x25D8))!.Signature);
        // wątek bez .NET skacze pod zły adres: Windows kończy proces kodem c0000409, moduł „unknown”
        var th = CrashEvents.Describe([CrashEvents.Parse(AppError("2026-12-04T20:17:21Z", "unknown", "c0000409", "00007ff81718428f", "0x1D10", modVer: "0.0.0.0"))!], Run(0x1D10))!;
        Assert.Equal("unknown · c0000409", th.Signature);
        Assert.True(CrashEvents.IsRuntimeModule("CoreCLR.dll"));
        Assert.False(CrashEvents.IsRuntimeModule("nvwgf2umx.dll"));
    }

    [Fact]
    public void ZapytanieIPomocnicze()
    {
        Assert.Equal("*[System[((Provider[@Name='Application Error'] and EventID=1000) or (Provider[@Name='.NET Runtime'] and (EventID=1023 or EventID=1025 or EventID=1026))) and TimeCreated[@SystemTime>='2026-12-04T19:59:55.000Z']]]",
            CrashEvents.Query(T0.AddSeconds(-5)));
        Assert.Equal("31.0.15.3623", CrashEvents.DriverVersion((31L << 48) | (0L << 32) | (15L << 16) | 3623L));
        Assert.Equal("c0000005", CrashEvents.Code("0xC0000005"));
        Assert.Null(CrashEvents.Code("zły"));
        Assert.Equal("uszkodzona pamięć sterty", CrashEvents.CodeText("c0000374"));
    }

    [Fact]
    public void ZnacznikUruchomienia()
    {
        var m = Run() with { Clean = false, Updated = 123 };
        var back = RunMarker.Parse(m.ToJson());
        Assert.Equal(m, back);
        Assert.Contains("\"czysto\":false", m.ToJson());
        Assert.DoesNotContain("koderPowod", m.ToJson()); // puste pola nie trafiają do pliku
        Assert.Null(RunMarker.Parse("{zły"));
        Assert.Null(RunMarker.Parse("""{"pid":0,"start":5}"""));
        Assert.Null(RunMarker.Parse(""));
        Assert.True(RunMarker.Parse("""{"pid":5,"start":9,"czysto":true}""")!.Clean);
    }
}
