using System.Text.Json;

namespace Zelo.Core;

/// <summary>
/// O Windows Installer (msiexec) faz uma instalação por vez no PC inteiro. Enquanto uma está no meio,
/// ele segura a trava "Global\_MSIExecute" e qualquer outra recebe "Outra instalação já está em andamento" (1618).
///
/// Se um instalador travar escondido (o serviço do Zelo não mostra janelas) e o Zelo encerrar só o winget,
/// a instalação continua presa dentro do serviço do Windows Installer e bloqueia todas as outras até reiniciar.
/// Aqui o Zelo confere essa trava e, quando foi ele quem deixou a instalação presa, a encerra.
/// </summary>
public static class InstaladorDoWindows
{
    internal const string Trava = @"Global\_MSIExecute";

    /// <summary>true: há uma instalação em andamento; false: livre; null: não deu para saber (sem permissão).</summary>
    public static bool? Ocupado(string trava = Trava)
    {
        try
        {
            if (!Mutex.TryOpenExisting(trava, out var m)) return false;
            using (m)
            {
                bool pegou;
                try { pegou = m.WaitOne(0); }
                catch (AbandonedMutexException) { pegou = true; } // quem segurava morreu: está livre
                if (!pegou) return true;
                m.ReleaseMutex(); // só conferiu; devolve na hora
                return false;
            }
        }
        catch (UnauthorizedAccessException) { return null; }
        catch { return null; }
    }

    /// <summary>Espera a trava ficar livre por até <paramref name="limite"/>. Devolve true se ficou livre.</summary>
    public static async Task<bool> EsperarLivreAsync(TimeSpan limite, CancellationToken ct, string trava = Trava)
    {
        var fim = DateTime.UtcNow + limite;
        while (true)
        {
            if (Ocupado(trava) != true) return true;
            if (DateTime.UtcNow >= fim) return false;
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
        }
    }

    /// <summary>
    /// Depois de interromper uma instalação que travou: se a trava continuar presa, encerra os processos que o
    /// serviço do Windows Installer abriu desde <paramref name="desde"/> (as "ações personalizadas" do instalador,
    /// que é onde ele fica esperando). Sem elas, o Windows Installer desfaz a instalação pela metade e solta a trava.
    /// Em último caso, para o serviço do Windows Installer (ele volta sozinho na próxima instalação).
    /// </summary>
    public static async Task<string> LiberarAsync(DateTime desde, Action<string> log, CancellationToken ct)
    {
        if (await EsperarLivreAsync(TimeSpan.FromSeconds(30), ct)) return "O Windows Installer ficou livre sozinho.";

        var encerrados = await EncerrarDescendentesAsync(ServicoMsi, desde, ct);
        log($"   Windows Installer: ainda ocupado; encerrados {encerrados.Count} processo(s) da instalação travada"
            + (encerrados.Count > 0 ? ": " + string.Join(", ", encerrados) : "") + ".");
        if (await EsperarLivreAsync(TimeSpan.FromSeconds(90), ct))
            return "A instalação travada foi encerrada e o Windows Installer voltou a aceitar instalações.";

        log("   Windows Installer: continua ocupado; parando o serviço do Windows Installer.");
        // Com limite: parar um serviço travado também pode travar.
        using (var limite = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            limite.CancelAfter(TimeSpan.FromMinutes(2));
            try { await Executor.PowerShellAsync("Stop-Service -Name msiserver -Force -ErrorAction Stop", limite.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { log("   Windows Installer: o serviço não parou em 2 minutos."); }
        }
        if (await EsperarLivreAsync(TimeSpan.FromSeconds(60), ct))
            return "O serviço do Windows Installer foi reiniciado e voltou a aceitar instalações.";
        return "O Windows Installer continua ocupado. Reinicie o PC (Iniciar → Energia → Reiniciar; \"Desligar\" não resolve).";
    }

    internal const string ServicoMsi = "msiserver";

    /// <summary>
    /// Encerra os processos descendentes do processo de um serviço criados a partir de <paramref name="desde"/>.
    /// O processo do serviço em si fica. Devolve "nome (PID)" de cada um encerrado.
    /// </summary>
    internal static async Task<List<string>> EncerrarDescendentesAsync(string servico, DateTime desde, CancellationToken ct, int? pidRaiz = null)
    {
        var script = """
            $raiz = {{RAIZ}}
            if ($raiz -le 0) {
              $s = Get-CimInstance Win32_Service -Filter "Name='{{SERVICO}}'"
              if (-not $s -or $s.ProcessId -le 0) { '[]'; return }
              $raiz = [int]$s.ProcessId
            }
            $desde = [DateTime]::FromFileTimeUtc({{DESDE}})
            $todos = @(Get-CimInstance Win32_Process | Select-Object ProcessId, ParentProcessId, Name, CreationDate)
            $filhos = @{}
            foreach ($p in $todos) {
              if (-not $filhos.ContainsKey([int]$p.ParentProcessId)) { $filhos[[int]$p.ParentProcessId] = @() }
              $filhos[[int]$p.ParentProcessId] += $p
            }
            $fila = New-Object System.Collections.Queue
            $fila.Enqueue($raiz)
            $achados = @()
            while ($fila.Count -gt 0) {
              $pid0 = [int]$fila.Dequeue()
              foreach ($f in @($filhos[$pid0])) {
                if (-not $f -or [int]$f.ProcessId -eq $pid0) { continue }
                $fila.Enqueue([int]$f.ProcessId)
                if ($f.CreationDate -and $f.CreationDate.ToUniversalTime() -ge $desde) { $achados += $f }
              }
            }
            $nomes = @()
            # Do mais novo para o mais velho: quem foi aberto por último costuma ser a janela que espera resposta.
            foreach ($f in ($achados | Sort-Object CreationDate -Descending)) {
              try { Stop-Process -Id $f.ProcessId -Force -ErrorAction Stop; $nomes += ('{0} ({1})' -f $f.Name, $f.ProcessId) } catch { }
            }
            ConvertTo-Json -Compress -InputObject @($nomes)
            """
            .Replace("{{RAIZ}}", (pidRaiz ?? 0).ToString())
            .Replace("{{SERVICO}}", servico.Replace("'", ""))
            .Replace("{{DESDE}}", desde.ToUniversalTime().ToFileTimeUtc().ToString());
        var r = await Executor.PowerShellAsync(script, ct);
        var lista = new List<string>();
        try
        {
            var json = r.Saida.Trim().Split('\n').LastOrDefault(l => l.TrimStart().StartsWith('[')) ?? "[]";
            using var doc = JsonDocument.Parse(json);
            foreach (var e in doc.RootElement.EnumerateArray()) if (e.GetString() is { } s) lista.Add(s);
        }
        catch { }
        return lista;
    }
}
