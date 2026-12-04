using ControleTecnico.Data;
using ControleTecnico.Models;

namespace ControleTecnico.Logic;

/// <summary>Foto consistente dos dados para os cálculos (mapa, agenda, conflitos).
/// Carregada uma vez por atualização de tela, não a cada renderização.</summary>
public sealed class Snapshot
{
    public Dictionary<string, Tecnico> Tecnicos { get; private set; } = new();
    /// <summary>Todos os técnicos, só para mostrar o NOME num compromisso de uma viagem da BU da pessoa
    /// quando o técnico é de outra BU (ele não aparece em listas, mapa nem agenda).</summary>
    private Dictionary<string, Tecnico>? _todosTecnicos;
    public Dictionary<string, Viagem> Viagens { get; private set; } = new();
    public List<Trecho> Trechos { get; private set; } = new();
    public List<Atendimento> Atendimentos { get; private set; } = new();
    public List<Indisponibilidade> Indisp { get; private set; } = new();
    public Dictionary<string, Planta> Plantas { get; init; } = new();
    public Dictionary<string, Cliente> Clientes { get; init; } = new();
    public Dictionary<string, Servico> Servicos { get; init; } = new();
    public Dictionary<string, Especialidade> Especialidades { get; init; } = new();
    public List<ConfirmacaoLocal> Confirmacoes { get; private set; } = new();
    /// <summary>Feriados cadastrados pela equipe (os nacionais são calculados): ver Feriados.</summary>
    public string FeriadosCfg { get; init; } = "";
    public List<Documento> Documentos { get; private set; } = new();
    public List<Requisito> Requisitos { get; init; } = new();
    public string FusoPadrao { get; init; } = "America/Sao_Paulo";
    public int[] DiasAlerta { get; init; } = { 30, 60, 90 };
    public int ConfirmacaoHoras { get; init; } = 24;
    /// <summary>Base de cada BU (HSA, HCHL, HPU): onde o técnico fica quando não está em viagem nem em atendimento
    /// (Administração → Configurações).</summary>
    public Dictionary<string, Sede> Sedes { get; init; } = new();
    /// <summary>Base da BU (HSA quando a BU não tem cadastro).</summary>
    public Sede SedeBu(string? bu) => Sedes.GetValueOrDefault(string.IsNullOrWhiteSpace(bu) ? Vocab.BuPadrao : bu!) ?? Sedes.GetValueOrDefault(Vocab.BuPadrao) ?? new Sede { Bu = Vocab.BuPadrao, Nome = NomeSedePadrao(Vocab.BuPadrao) };
    public Sede SedeDe(Tecnico? t) => SedeBu(Vocab.BuDe(t));
    public Sede SedeDe(string tecnicoId) => SedeDe(Tecnicos.GetValueOrDefault(tecnicoId ?? ""));
    // atalhos da base da HSA (compatibilidade)
    public string HowdenNome => SedeBu(Vocab.BuPadrao).Nome;
    public string HowdenEndereco => SedeBu(Vocab.BuPadrao).Endereco;
    public double? HowdenLat => SedeBu(Vocab.BuPadrao).Lat;
    public double? HowdenLon => SedeBu(Vocab.BuPadrao).Lon;
    public string HowdenNivel => SedeBu(Vocab.BuPadrao).Nivel;

    /// <summary>Chave de configuração da base da BU: a HSA usa as chaves antigas (howden_*), as outras howden_{bu}_*.</summary>
    public static string CfgSede(string bu, string campo) => bu == Vocab.BuPadrao ? $"howden_{campo}" : $"howden_{bu.ToLowerInvariant()}_{campo}";
    public static string NomeSedePadrao(string bu) => bu switch { "HCHL" => "Howden Chile", "HPU" => "Howden Perú", _ => "Howden South America" };

    /// <summary>Nível de precisão da posição de uma planta: manual | endereco | cep | cidade | estado | pais | "" (sem posição).</summary>
    public static string NivelPlanta(Planta? p) =>
        p is null || !p.TemCoord ? "" : p.GeoStatus == "manual" ? "manual" : string.IsNullOrEmpty(p.GeoNivel) ? "cidade" : p.GeoNivel;   // sem nível registrado: localizada antes da conferência de precisão -> tratada como aproximada
    /// <summary>Posição que pode ir para o mapa: exata ou, no máximo, aproximada pela cidade. Estado/país nunca (ficaria "no meio do nada").</summary>
    public static bool Aproveitavel(string nivel) => Geocoder.Precisao(nivel) >= Geocoder.Precisao("cidade");
    public static bool Exata(string nivel) => Geocoder.Precisao(nivel) >= Geocoder.Precisao("endereco");

    public static Snapshot Carregar(Db db)
    {
        var ci = System.Globalization.CultureInfo.InvariantCulture; var nf = System.Globalization.NumberStyles.Float;
        var plantas = db.Plantas.Todos().ToDictionary(x => x.Id);
        // posição vaga (só estado/país) não vale como localização: some do mapa até ser corrigida
        foreach (var p in plantas.Values) if (p.TemCoord && !Aproveitavel(NivelPlanta(p))) { p.Lat = null; p.Lon = null; }
        var tecnicos = db.Tecnicos.Todos().ToDictionary(x => x.Id);
        foreach (var t in tecnicos.Values)
        {
            var vaga = t.CasaLat is not null && !string.IsNullOrEmpty(t.CasaGeoNivel) && !Aproveitavel(t.CasaGeoNivel);
            if (vaga)
            {
                if (t.OrigemLat == t.CasaLat && t.OrigemLon == t.CasaLon) { t.OrigemLat = null; t.OrigemLon = null; }   // copiada da casa vaga
                t.CasaLat = null; t.CasaLon = null;
            }
        }
        var trechos = db.Trechos.Todos();
        foreach (var t in trechos)
        {
            // a planta manda: usa a posição atual (corrigida) da planta, nunca a copiada no trecho
            if (!string.IsNullOrEmpty(t.DestPlantaId) && plantas.TryGetValue(t.DestPlantaId, out var pd)) { t.DestLat = pd.Lat; t.DestLon = pd.Lon; }
            if (!string.IsNullOrEmpty(t.OrigemPlantaId) && plantas.TryGetValue(t.OrigemPlantaId, out var po)) { t.OrigemLat = po.Lat; t.OrigemLon = po.Lon; }
        }
        Vocab.TiposIndExtras = Vocab.LerTiposExtras(db.Cfg(Vocab.CfgTiposCompromisso));
        Vocab.TiposAgendaCfg = Vocab.LerTiposAgenda(db.Cfg(Vocab.CfgTiposAgenda));
        var sedes = new Dictionary<string, Sede>();
        foreach (var (bu, _) in Vocab.Bus)
        {
            var niv = db.Cfg(CfgSede(bu, "nivel")); var exata = Exata(niv);
            sedes[bu] = new Sede
            {
                Bu = bu, Nome = db.Cfg(CfgSede(bu, "nome"), NomeSedePadrao(bu)), Endereco = db.Cfg(CfgSede(bu, "endereco")), Nivel = niv,
                // a base só vai ao mapa com posição EXATA (endereço encontrado ou marcada à mão)
                Lat = exata && double.TryParse(db.Cfg(CfgSede(bu, "lat")), nf, ci, out var la) ? la : null,
                Lon = exata && double.TryParse(db.Cfg(CfgSede(bu, "lon")), nf, ci, out var lo) ? lo : null,
            };
        }
        var confs = db.Confirmacoes.Todos();
        foreach (var c in confs)
        {
            var sede = sedes.GetValueOrDefault(Vocab.BuDe(tecnicos.GetValueOrDefault(c.TecnicoId))) ?? sedes[Vocab.BuPadrao];
            // "na base" (e o antigo "em casa", que deixou de existir): sempre a posição cadastrada da base da BU do técnico
            if (c.PlantaId is ConfirmacaoLocal.Howden or ConfirmacaoLocal.Casa || (string.IsNullOrEmpty(c.PlantaId) && c.Lat is null && sedes.Values.Any(x => DocEngine.Norm(c.Texto) == DocEngine.Norm(x.Nome))))
            { c.Lat = sede.Lat; c.Lon = sede.Lon; if (c.PlantaId == ConfirmacaoLocal.Casa) { c.PlantaId = ConfirmacaoLocal.Howden; c.Texto = sede.Nome; } }
            else if (!string.IsNullOrEmpty(c.PlantaId) && plantas.TryGetValue(c.PlantaId, out var pc)) { c.Lat = pc.Lat; c.Lon = pc.Lon; }
        }
        return new Snapshot
        {
            Tecnicos = tecnicos, Viagens = db.Viagens.Todos().ToDictionary(x => x.Id), Trechos = trechos,
            Atendimentos = db.Atendimentos.Todos(), Indisp = db.Indisponibilidades.Todos(), Plantas = plantas,
            Clientes = db.Clientes.Todos().ToDictionary(x => x.Id), Servicos = db.Servicos.Todos().ToDictionary(x => x.Id),
            Especialidades = db.Especialidades.Todos().ToDictionary(x => x.Id), Confirmacoes = confs, FeriadosCfg = db.Cfg(Feriados.CfgChave),
            Documentos = db.Documentos.Todos(), Requisitos = db.Requisitos.Todos(),
            FusoPadrao = db.FusoPadrao, DiasAlerta = db.DiasAlerta, ConfirmacaoHoras = db.ConfirmacaoValidadeHoras,
            Sedes = sedes,
        };
    }

    /// <summary>Só as viagens das BUs que a pessoa enxerga (com seus trechos e atendimentos). Todos enxergam a HSA (Brasil). Atendimentos avulsos,
    /// técnicos, plantas e indisponibilidades continuam visíveis: são recursos compartilhados entre as BUs.</summary>
    public Snapshot ParaAtor(Ator a)
    {
        if (a.VeTodasBus) return this;   // (técnicos e viagens de todas as BUs)
        var c = (Snapshot)MemberwiseClone();
        c._todosTecnicos = Tecnicos;
        c.Tecnicos = Tecnicos.Values.Where(a.VeTecnicoBu).ToDictionary(t => t.Id);
        c.Indisp = Indisp.Where(i => c.Tecnicos.ContainsKey(i.TecnicoId)).ToList();
        c.Confirmacoes = Confirmacoes.Where(x => c.Tecnicos.ContainsKey(x.TecnicoId)).ToList();
        c.Documentos = Documentos.Where(d => c.Tecnicos.ContainsKey(d.TecnicoId)).ToList();
        // viagens das BUs que a pessoa enxerga e também as de outra BU que levam um técnico que ela enxerga
        // (a agenda do técnico precisa mostrar tudo o que ele tem, para não marcar duas coisas ao mesmo tempo)
        c.Viagens = Viagens.Values.Where(v => a.VeViagemBu(v) || Ids(v.TecnicoIds).Any(c.Tecnicos.ContainsKey)).ToDictionary(v => v.Id);
        c.Trechos = Trechos.Where(t => c.Viagens.ContainsKey(t.ViagemId)).ToList();
        c.Atendimentos = Atendimentos.Where(x => string.IsNullOrEmpty(x.ViagemId) || c.Viagens.ContainsKey(x.ViagemId)).ToList();
        return c;
    }

    public static string[] Ids(string? csv) =>
        (csv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public Planta? Planta(string? id) => !string.IsNullOrEmpty(id) && Plantas.TryGetValue(id, out var p) ? p : null;
    public Cliente? Cliente(string? id) => !string.IsNullOrEmpty(id) && Clientes.TryGetValue(id, out var p) ? p : null;
    public Servico? Servico(string? id) => !string.IsNullOrEmpty(id) && Servicos.TryGetValue(id, out var p) ? p : null;
    public Tecnico? Tecnico(string? id) => !string.IsNullOrEmpty(id) && Tecnicos.TryGetValue(id, out var p) ? p : null;
    /// <summary>Nome do técnico mesmo que seja de outra BU (para compromissos de viagens da BU da pessoa).</summary>
    public string NomeTecnico(string? id) => Tecnico(id)?.Nome ?? (!string.IsNullOrEmpty(id) && _todosTecnicos is not null && _todosTecnicos.TryGetValue(id, out var t) ? t.Nome : "");
    public Viagem? Viagem(string? id) => !string.IsNullOrEmpty(id) && Viagens.TryGetValue(id, out var p) ? p : null;

    public string NomePlanta(string? id)
    {
        var p = Planta(id);
        return p is null ? "" : (Cliente(p.ClienteId)?.Nome is { } c ? $"{c} · {p.Nome}" : p.Nome);
    }
}

/// <summary>Base de uma BU (escritório/oficina da Howden no país).</summary>
public sealed class Sede
{
    public string Bu { get; init; } = "";
    public string Nome { get; init; } = "";
    public string Endereco { get; init; } = "";
    public string Nivel { get; init; } = "";
    public double? Lat { get; init; }
    public double? Lon { get; init; }
}
