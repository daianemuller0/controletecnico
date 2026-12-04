using System.Security.Claims;
using ControleTecnico.Models;

namespace ControleTecnico.Logic;

public enum Perm
{
    VerEquipe, VerContatos, EditarTecnicos, EditarClientes, EditarViagens, VerReservas, VerAnexosViagem,
    EditarAgenda, VerDocsConteudo, VerDocsStatus, EditarDocs, EditarRequisitos, ConfirmarLocal,
    Administrar, VerAuditoria,
    // Planner de Manutenção
    PlannerVer, PlannerEditar, PlannerCustos,
}

/// <summary>Quem está operando: papel + (para o técnico) a que ficha está ligado.
/// Todas as regras de permissão do servidor passam por aqui.</summary>
public sealed class Ator
{
    public string Login { get; init; } = "";
    public string Nome { get; init; } = "";
    public string Papel { get; init; } = Roles.Consulta;
    public string TecnicoId { get; init; } = "";
    /// <summary>BUs da pessoa: as que ela altera (vazio = todas). Além delas, todos enxergam a HSA (Brasil).</summary>
    public IReadOnlyCollection<string> Bus { get; init; } = Array.Empty<string>();
    /// <summary>Idioma escolhido (pt | es).</summary>
    public string Idioma { get; init; } = "pt";
    public bool VeTodasBus => Bus.Count == 0;
    private static string Bu(string? bu) => string.IsNullOrWhiteSpace(bu) ? Vocab.BuPadrao : bu;
    /// <summary>Altera dados desta BU (viagens, técnicos, agenda): só as BUs da pessoa.</summary>
    public bool EditaBu(string? bu) => VeTodasBus || Bus.Contains(Bu(bu));
    /// <summary>Enxerga esta BU: as da pessoa e, para todos, a HSA (as logins da HCHL e da HPU veem tudo do Brasil).</summary>
    public bool VeBu(string? bu) => EditaBu(bu) || Bu(bu) == Vocab.BuPadrao;
    public bool VeViagemBu(Viagem? v) => v is not null && VeBu(Vocab.BuDe(v));
    public bool VeTecnicoBu(Tecnico? t) => t is not null && VeBu(Vocab.BuDe(t));
    public bool EditaViagemBu(Viagem? v) => v is not null && EditaBu(Vocab.BuDe(v));
    public bool EditaTecnicoBu(Tecnico? t) => t is not null && EditaBu(Vocab.BuDe(t));
    /// <summary>BUs que a pessoa altera (todas, quando não tem restrição), na ordem HSA, HCHL, HPU.</summary>
    public List<string> BusEditaveis() => Vocab.Bus.Select(b => b.Cod).Where(EditaBu).ToList();
    public static IReadOnlyCollection<string> LerBus(string? csv) =>
        (csv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(Vocab.BuValida).Distinct().ToArray();

    public static readonly Ator Sistema = new() { Login = "sistema", Nome = "Sistema", Papel = Roles.Admin };

    private static readonly Dictionary<Perm, string[]> Matriz = new()
    {
        [Perm.VerEquipe] = new[] { Roles.Admin, Roles.Gestao, Roles.Controladoria, Roles.Consulta },
        [Perm.VerContatos] = new[] { Roles.Admin, Roles.Gestao, Roles.Controladoria },
        [Perm.EditarTecnicos] = new[] { Roles.Admin, Roles.Gestao },
        [Perm.EditarClientes] = new[] { Roles.Admin, Roles.Gestao, Roles.Controladoria },
        [Perm.EditarViagens] = new[] { Roles.Admin, Roles.Gestao, Roles.Controladoria },
        [Perm.VerReservas] = new[] { Roles.Admin, Roles.Gestao, Roles.Controladoria },
        [Perm.VerAnexosViagem] = new[] { Roles.Admin, Roles.Gestao, Roles.Controladoria },
        [Perm.EditarAgenda] = new[] { Roles.Admin, Roles.Gestao, Roles.Controladoria },
        [Perm.VerDocsConteudo] = new[] { Roles.Admin, Roles.Gestao },
        [Perm.VerDocsStatus] = new[] { Roles.Admin, Roles.Gestao, Roles.Controladoria, Roles.Consulta },
        [Perm.EditarDocs] = new[] { Roles.Admin, Roles.Gestao },
        [Perm.EditarRequisitos] = new[] { Roles.Admin, Roles.Gestao },
        [Perm.ConfirmarLocal] = new[] { Roles.Admin, Roles.Gestao, Roles.Controladoria },
        [Perm.Administrar] = new[] { Roles.Admin },
        [Perm.VerAuditoria] = new[] { Roles.Admin, Roles.Gestao },
        // Planner: Administrador = tudo · Gestão = gestor de manutenção · Controladoria = planejador · Consulta = visualizador
        // Técnico: vê e atualiza só o que está atribuído a ele (regra no serviço do Planner)
        [Perm.PlannerVer] = new[] { Roles.Admin, Roles.Gestao, Roles.Controladoria, Roles.Consulta, Roles.Tecnico },
        [Perm.PlannerEditar] = new[] { Roles.Admin, Roles.Gestao, Roles.Controladoria },
        [Perm.PlannerCustos] = new[] { Roles.Admin, Roles.Gestao },
    };

    /// <summary>Planner de Manutenção ligado? Desligado (Planner:Ativo = false no appsettings), some do menu e
    /// ninguém acessa — nem o administrador. Os dados já gravados ficam guardados.</summary>
    public static bool PlannerAtivo { get; set; } = true;

    /// <summary>Permissão geral (sem referência a um técnico específico).</summary>
    public bool Pode(Perm p)
    {
        if (!PlannerAtivo && p is Perm.PlannerVer or Perm.PlannerEditar or Perm.PlannerCustos) return false;
        return Matriz.TryGetValue(p, out var papeis) && papeis.Contains(Papel);
    }

    /// <summary>Permissão sobre os dados de UM técnico: o papel Técnico só vale na própria ficha.</summary>
    public bool Pode(Perm p, string? tecnicoId)
    {
        if (Pode(p)) return true;
        if (Papel != Roles.Tecnico || string.IsNullOrEmpty(TecnicoId) || TecnicoId != tecnicoId) return false;
        return p is Perm.VerEquipe or Perm.VerContatos or Perm.VerDocsConteudo or Perm.VerDocsStatus
            or Perm.EditarDocs or Perm.ConfirmarLocal or Perm.VerReservas or Perm.VerAnexosViagem;
    }

    /// <summary>Lança se não puder — usado pelas operações de escrita.</summary>
    public void Exigir(Perm p, string? tecnicoId = null)
    {
        if (!Pode(p, tecnicoId))
            throw new UnauthorizedAccessException($"O perfil {Roles.Label(Papel)} não tem permissão para esta operação.");
    }

    /// <summary>O técnico enxerga só a própria agenda; os demais perfis enxergam a equipe.</summary>
    public bool VeTodaEquipe => Pode(Perm.VerEquipe);

    public bool VeTecnico(string tecnicoId) => VeTodaEquipe || (Papel == Roles.Tecnico && TecnicoId == tecnicoId);

    public static Ator De(ClaimsPrincipal? u)
    {
        if (u?.Identity is not { IsAuthenticated: true }) return new Ator();
        return new Ator
        {
            Login = u.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "",
            Nome = u.Identity?.Name ?? "",
            Papel = Roles.Normalize(u.FindFirst(ClaimTypes.Role)?.Value),
            TecnicoId = u.FindFirst("tecnico")?.Value ?? "",
            Bus = LerBus(u.FindFirst("bus")?.Value),
            Idioma = u.FindFirst("idioma")?.Value is "es" ? "es" : "pt",
        };
    }
}
