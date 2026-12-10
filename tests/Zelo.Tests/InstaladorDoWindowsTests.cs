using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;
using Zelo.Core;

namespace Zelo.Tests;

public class InstaladorDoWindowsTests
{
    private readonly ITestOutputHelper _saida;
    public InstaladorDoWindowsTests(ITestOutputHelper saida) => _saida = saida;

    /// <summary>Uma trava segurada por outra thread conta como "ocupado"; solta, conta como livre.</summary>
    [Fact]
    public async Task ReconheceATravaSeguradaESolta()
    {
        var nome = @"Global\ZeloTeste-" + Guid.NewGuid().ToString("N");
        Assert.False(InstaladorDoWindows.Ocupado(nome)); // nem existe

        using var segurando = new ManualResetEventSlim();
        using var soltar = new ManualResetEventSlim();
        var dono = new Thread(() =>
        {
            using var m = new Mutex(true, nome);
            segurando.Set();
            soltar.Wait();
            m.ReleaseMutex();
        });
        dono.Start();
        segurando.Wait();
        Assert.True(InstaladorDoWindows.Ocupado(nome));
        Assert.False(await InstaladorDoWindows.EsperarLivreAsync(TimeSpan.FromSeconds(1), CancellationToken.None, nome));

        soltar.Set();
        dono.Join();
        Assert.True(await InstaladorDoWindows.EsperarLivreAsync(TimeSpan.FromSeconds(5), CancellationToken.None, nome));
    }

    [Fact]
    public void TravaRealDoWindowsInstallerPodeSerLida()
    {
        var r = InstaladorDoWindows.Ocupado();
        _saida.WriteLine($"Windows Installer ocupado agora: {r?.ToString() ?? "não deu para saber"}");
        Assert.NotNull(r); // o runner roda como administrador: sempre dá para saber
    }

    /// <summary>
    /// Simula o instalador travado: um processo "pai" (no papel do serviço do Windows Installer) abriu um filho
    /// que fica esperando. O Zelo encerra o filho aberto depois do início e deixa o pai.
    /// </summary>
    [Fact]
    public async Task EncerraOsProcessosAbertosPelaInstalacaoTravada()
    {
        var inicio = DateTime.Now.AddSeconds(-2);
        using var pai = Process.Start(new ProcessStartInfo("powershell.exe",
            "-NoProfile -Command \"$p = Start-Process -FilePath ping.exe -ArgumentList '-n','300','127.0.0.1' -NoNewWindow -PassThru; $p.WaitForExit()\"")
        { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            Process? filho = null;
            for (int i = 0; i < 40 && filho is null; i++)
            {
                await Task.Delay(500);
                filho = Process.GetProcessesByName("PING").FirstOrDefault(p => { try { return p.StartTime >= inicio; } catch { return false; } });
            }
            Assert.NotNull(filho);

            var encerrados = await InstaladorDoWindows.EncerrarDescendentesAsync("nenhum", inicio, CancellationToken.None, pai.Id);
            _saida.WriteLine("Encerrados: " + string.Join(", ", encerrados));
            Assert.Contains(encerrados, e => e.StartsWith("PING", StringComparison.OrdinalIgnoreCase));
            Assert.True(filho!.WaitForExit(10_000), "o processo filho continuou rodando");
            Assert.DoesNotContain(encerrados, e => e.Contains($"({pai.Id})"));
        }
        finally
        {
            try { pai.Kill(true); } catch { }
        }
    }
}
