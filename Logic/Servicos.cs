using System.Security.Cryptography;
using ControleTecnico.Data;
using ControleTecnico.Models;

namespace ControleTecnico.Logic;

public sealed class ResultadoViagem
{
    public List<string> Erros { get; } = new();
    public List<string> Avisos { get; } = new();
    public List<Conflito> Conflitos { get; set; } = new();
    public List<Aptidao> Aptidoes { get; } = new();
    /// <summary>Plantas usadas na viagem que não têm cidade: a tela pede a cidade e grava no cadastro.</summary>
    public List<string> PlantasSemCidade { get; } = new();
    public bool ConflitoErro => Conflitos.Any(c => c.Erro);
    public bool RequisitoBloqueante => Aptidoes.Any(a => a.Bloqueado);
    public bool PodeConfirmar => Erros.Count == 0 && !ConflitoErro && !RequisitoBloqueante;
}

/// <summary>Operações de escrita e regras de negócio. TODA permissão é verificada aqui,
/// no servidor — a interface apenas esconde botões por conveniência.</summary>
public sealed partial class Servicos
{
    public Db Db { get; }
    public Armazenamento Arquivos { get; }

    public Servicos(Db db, Armazenamento arq) { Db = db; Arquivos = arq; }

    // ------------------------------------------------------------ auditoria
    public void Auditar(Ator a, string acao, string entidade, string id, string resumo) =>
        Db.Auditorias.Salvar(new Auditoria
        {
            Quando = DateTime.UtcNow, Usuario = string.IsNullOrEmpty(a.Login) ? a.Nome : a.Login, Papel = a.Papel,
            Acao = acao, Entidade = entidade, EntidadeId = id, Resumo = resumo,
        });

    public Snapshot Foto() => Snapshot.Carregar(Db);
    /// <summary>Foto dos dados que esta pessoa enxerga (viagens só das BUs dela).</summary>
    public Snapshot Foto(Ator a) => Snapshot.Carregar(Db).ParaAtor(a);

    // ------------------------------------------------------------- viagens
    public static string Csv(IEnumerable<string> ids) => string.Join(",", ids.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct());

    /// <summary>Valida uma viagem ainda não gravada: erros de preenchimento, avisos,
    /// conflitos de agenda e aptidão documental de cada técnico.</summary>
    public ResultadoViagem Validar(Viagem v, List<Trecho> trechos, List<Atendimento> atends, bool simularConfirmada = false)
    {
        var r = new ResultadoViagem();
        var snap = Foto();
        var tecs = Snapshot.Ids(v.TecnicoIds);
        var rascunho = v.Status == Vocab.ViagemRascunho && !simularConfirmada;

        if (tecs.Length == 0) r.Erros.Add("Selecione ao menos um técnico participante.");
        foreach (var id in tecs)
            if (!snap.Tecnicos.TryGetValue(id, out var t)) r.Erros.Add($"Técnico {id} não encontrado.");
            else if (!t.Ativo) r.Erros.Add($"{t.Nome} está inativo.");
        if (string.IsNullOrWhiteSpace(v.PlantaId) && atends.Count == 0 && !rascunho)
            r.Erros.Add("Informe a planta de destino ou ao menos um atendimento.");
        if (!string.IsNullOrEmpty(v.PlantaId) && snap.Planta(v.PlantaId) is null) r.Erros.Add("Planta de destino não encontrada.");

        // planta sem cidade: não dá para localizar no mapa nem planejar o deslocamento; a tela pede a cidade
        var usadas = new[] { v.PlantaId }.Concat(atends.Select(x => x.PlantaId)).Concat(trechos.Select(x => x.DestPlantaId)).Concat(trechos.Select(x => x.OrigemPlantaId))
            .Where(x => !string.IsNullOrEmpty(x)).Distinct();
        foreach (var pid in usadas)
            if (snap.Planta(pid) is { } pl && string.IsNullOrWhiteSpace(pl.Cidade))
            {
                r.PlantasSemCidade.Add(pid);
                (rascunho ? r.Avisos : r.Erros).Add($"A planta \"{snap.NomePlanta(pid)}\" não tem cidade cadastrada: informe a cidade para localizá-la no mapa.");
            }

        var n = 0;
        foreach (var t in trechos)
        {
            n++;
            var rot = $"Trecho {n}";
            if (string.IsNullOrWhiteSpace(t.Origem) || string.IsNullOrWhiteSpace(t.Destino))
                (rascunho ? r.Avisos : r.Erros).Add($"{rot}: informe origem e destino.");
            var (ini, fim) = AgendaEngine.Janela(t);
            if (ini is null || fim is null)
                (rascunho ? r.Avisos : r.Erros).Add($"{rot}: informe saída e chegada (ou saída/chegada e a duração). Sem horários o trecho não aparece na agenda.");
            else if (fim <= ini) r.Erros.Add($"{rot}: a chegada deve ser posterior à saída.");
            if (t.Modal == Vocab.ModalAviao && string.IsNullOrWhiteSpace(t.Voo) && !rascunho) r.Avisos.Add($"{rot}: número do voo não informado.");
            if (t.DuracaoMin is < 0) r.Erros.Add($"{rot}: duração inválida.");
        }
        var ord = trechos.Where(t => t.PartidaPrev.HasValue).OrderBy(t => t.PartidaPrev).ToList();
        if (!trechos.Any(t => t.Tipo == Vocab.TrechoIda)) r.Avisos.Add("Nenhum trecho de ida programado.");
        if (!trechos.Any(t => t.Tipo == Vocab.TrechoRetorno))
            r.Avisos.Add("Retorno não programado: a localização do técnico após o atendimento ficará sem destino definido.");

        foreach (var a in atends)
        {
            var rot = "Atendimento " + (snap.NomePlanta(a.PlantaId) is { Length: > 0 } np ? $"({np})" : "");
            if (string.IsNullOrEmpty(a.PlantaId) || snap.Planta(a.PlantaId) is null) r.Erros.Add($"{rot}: selecione a planta.");
            if (a.FimPrev <= a.IniPrev) r.Erros.Add($"{rot}: o término deve ser posterior ao início.");
            if (a.IniReal.HasValue && a.FimReal.HasValue && a.FimReal <= a.IniReal) r.Erros.Add($"{rot}: término realizado anterior ao início realizado.");
            if (a.HorasPrev is < 0 || a.HorasReal is < 0) r.Erros.Add($"{rot}: horas não podem ser negativas.");
            foreach (var id in Snapshot.Ids(a.TecnicoIds))
                if (!tecs.Contains(id)) r.Erros.Add($"{rot}: o técnico {snap.Tecnico(id)?.Nome ?? id} não participa da viagem.");
        }
        foreach (var t in trechos)
            foreach (var id in Snapshot.Ids(t.TecnicoIds))
                if (!tecs.Contains(id)) r.Erros.Add($"Trecho {t.Origem}→{t.Destino}: o técnico {snap.Tecnico(id)?.Nome ?? id} não participa da viagem.");
        if (atends.Count == 0 && !rascunho) r.Avisos.Add("Nenhum atendimento programado (período de permanência na planta).");

        // ---- conflitos: remove a versão gravada da viagem e coloca a do formulário ----
        var vv = v.Copia<Viagem>();
        if (simularConfirmada && vv.Status is Vocab.ViagemRascunho or Vocab.ViagemPlanejada) vv.Status = Vocab.ViagemConfirmada;
        if (string.IsNullOrEmpty(vv.Id)) vv.Id = "_novo";
        snap.Trechos.RemoveAll(t => t.ViagemId == vv.Id);
        snap.Atendimentos.RemoveAll(a => a.ViagemId == vv.Id);
        snap.Viagens[vv.Id] = vv;
        foreach (var t in trechos) { var c = t.Copia<Trecho>(); c.ViagemId = vv.Id; if (string.IsNullOrEmpty(c.Id)) c.Id = "_t" + snap.Trechos.Count; snap.Trechos.Add(c); }
        foreach (var a in atends) { var c = a.Copia<Atendimento>(); c.ViagemId = vv.Id; if (string.IsNullOrEmpty(c.Id)) c.Id = "_a" + snap.Atendimentos.Count; snap.Atendimentos.Add(c); }
        if (vv.Status != Vocab.ViagemCancelada)
        {
            var eventos = AgendaEngine.Eventos(snap);
            var meus = eventos.Where(e => e.ViagemId == vv.Id).Select(e => e.Id).ToHashSet();
            r.Conflitos = AgendaEngine.Conflitos(snap, eventos).Where(c => meus.Contains(c.A.Id) || meus.Contains(c.B.Id)).ToList();

            // ---- aptidão documental ----
            var hoje = DocEngine.Hoje(snap.FusoPadrao);
            var linhas = atends.Count > 0
                ? atends.Select(a => (a, tecs: Snapshot.Ids(a.TecnicoIds).Length > 0 ? Snapshot.Ids(a.TecnicoIds) : tecs)).ToList()
                : new List<(Atendimento a, string[] tecs)>();
            var porTec = new Dictionary<string, List<Pendencia>>();
            foreach (var (a, ts) in linhas)
            {
                var serv = string.IsNullOrEmpty(a.ServicoId) ? v.ServicoId : a.ServicoId;
                var reqs = DocEngine.RequisitosDe(snap, new[] { serv }, new[] { a.PlantaId });
                var fuso = snap.Planta(a.PlantaId)?.FusoHorario;
                foreach (var tid in ts)
                {
                    if (!snap.Tecnicos.TryGetValue(tid, out var tec)) continue;
                    var ap = DocEngine.Avaliar(snap, tec, reqs, a.IniPrev, a.FimPrev, hoje, fuso);
                    if (!porTec.TryGetValue(tid, out var lst)) porTec[tid] = lst = new();
                    foreach (var p in ap.Pendencias)
                        if (!lst.Any(x => x.Requisito.Id == p.Requisito.Id && x.Tipo == p.Tipo)) lst.Add(p);
                }
            }
            foreach (var (tid, lst) in porTec)
                r.Aptidoes.Add(new Aptidao(snap.Tecnicos[tid], lst.Count == 0, lst.Any(p => p.Bloqueia), lst));
        }
        return r;
    }

    /// <summary>Classificações oferecidas na viagem: as da equipe e as já digitadas por alguém.</summary>
    public List<string> Classificacoes() =>
        Vocab.ClassificacoesPadrao.Concat(Vocab.LerClassificacoes(Db.Cfg(Vocab.CfgClassificacoes)))
            .Where(c => c != "").Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public Viagem SalvarViagem(Ator ator, Viagem v, List<Trecho> trechos, List<Atendimento> atends)
    {
        ator.Exigir(Perm.EditarViagens);
        var anterior = Db.Viagens.Obter(v.Id);
        // BU de origem: obrigatória na viagem nova; a pessoa só grava viagens das BUs dela
        if (anterior is not null && !ator.EditaViagemBu(anterior)) throw new UnauthorizedAccessException($"Esta viagem é da BU {Vocab.BuDe(anterior)}: você pode consultar, mas não alterar.");
        v.BU = (v.BU ?? "").Trim().ToUpperInvariant();
        // sem BU (viagem antiga, importação): mantém a anterior; senão a única BU da pessoa; senão HSA. As telas exigem a escolha.
        if (v.BU == "") v.BU = anterior is not null ? Vocab.BuDe(anterior) : ator.Bus.Count == 1 ? ator.Bus.First() : Vocab.BuPadrao;
        if (!Vocab.BuValida(v.BU)) throw new ValidacaoException("Selecione a BU de origem da viagem (HSA, HCHL ou HPU).");
        if (!ator.EditaBu(v.BU)) throw new UnauthorizedAccessException($"Você não lança viagens da BU {v.BU}.");
        v.TecnicoIds = Csv(Snapshot.Ids(v.TecnicoIds));
        var pedido = AplicarAutorizacaoHsa(ator, v, anterior);
        // a lista de verificação e os textos do e-mail da OS têm telas próprias: o formulário da viagem não os sobrescreve
        if (anterior is not null)
        {
            v.Checklist = anterior.Checklist; v.OsCc = anterior.OsCc; v.OsHotel = anterior.OsHotel; v.OsCarro = anterior.OsCarro; v.OsVoo = anterior.OsVoo;
            v.OsContato = anterior.OsContato; v.OsEscopo = anterior.OsEscopo; v.OsInfo = anterior.OsInfo; v.OsGeradoEm = anterior.OsGeradoEm; v.OsGeradoPor = anterior.OsGeradoPor;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(v.Checklist)) v.Checklist = Checklist.Gravar(Checklist.Novo());
            if (string.IsNullOrWhiteSpace(v.ResponsavelLogin) && Db.Usuarios.Obter(ator.Login) is { EquipeControle: true }) v.ResponsavelLogin = ator.Login;
        }
        if (!string.IsNullOrWhiteSpace(v.ResponsavelLogin))
        {
            var u = Db.Usuarios.Obter(v.ResponsavelLogin) ?? throw new ValidacaoException("Responsável da viagem não encontrado.");
            v.Responsavel = string.IsNullOrWhiteSpace(u.Nome) ? u.Id : u.Nome;
        }
        // classificação: grafia já conhecida; uma nova passa a ser oferecida nas próximas viagens
        var conhecidas = Classificacoes();
        v.Classificacao = Vocab.NormalizarClassificacao(v.Classificacao, conhecidas);
        if (v.Classificacao.Length > 40) throw new ValidacaoException("Classificação muito longa (até 40 caracteres).");
        if (v.Classificacao != "" && !conhecidas.Contains(v.Classificacao))
            Db.SetCfg(Vocab.CfgClassificacoes, string.Join("\n", Vocab.LerClassificacoes(Db.Cfg(Vocab.CfgClassificacoes)).Append(v.Classificacao)), ator.Login);
        // cliente contratante (opcional): só guarda quando é outro cliente, diferente do dono da planta (cliente final)
        // (escolhido na mesma lista do cliente final; igual ao cliente final = em aberto)
        v.ContratantePlantaId = (v.ContratantePlantaId ?? "").Trim();
        if (v.ContratantePlantaId == v.PlantaId) v.ContratantePlantaId = "";
        if (v.ContratantePlantaId != "" && Db.Plantas.Obter(v.ContratantePlantaId) is null) throw new ValidacaoException("Cliente (contratante) não encontrado.");
        v.ContratanteId = v.ContratantePlantaId == "" ? "" : Db.Plantas.Obter(v.ContratantePlantaId)!.ClienteId;
        var res = Validar(v, trechos, atends);
        if (res.Erros.Count > 0) throw new ValidacaoException(res.Erros);

        var exigeGate = v.Status is Vocab.ViagemConfirmada or Vocab.ViagemAndamento;
        if (exigeGate && !res.PodeConfirmar)
        {
            var motivos = new List<string>();
            motivos.AddRange(res.Conflitos.Where(c => c.Erro).Select(c => "Conflito: " + c.Motivo));
            foreach (var ap in res.Aptidoes.Where(a => a.Bloqueado))
                motivos.AddRange(ap.Pendencias.Where(p => p.Bloqueia).Select(p => $"{ap.Tecnico.Nome} — {p.Motivo}"));
            throw new ValidacaoException(new[] { "Não é possível confirmar a viagem:" }.Concat(motivos));
        }

        if (string.IsNullOrEmpty(v.Id) || anterior is null)
        {
            if (string.IsNullOrEmpty(v.Id)) v.Id = Repo<Viagem>.NovoId();
            if (string.IsNullOrEmpty(v.Codigo))
            {
                var ano = DateTime.UtcNow.Year;
                Db.Viagens.Recarregar();   // base compartilhada: outra máquina pode ter criado viagens agora
                var seq = Db.Viagens.Onde(x => x.Codigo.StartsWith($"V-{ano}-")).Select(x => int.TryParse(x.Codigo[^4..], out var n) ? n : 0).DefaultIfEmpty(0).Max() + 1;
                v.Codigo = $"V-{ano}-{seq:0000}";
            }
        }
        if (string.IsNullOrWhiteSpace(v.Responsavel)) v.Responsavel = ator.Nome;
        v.Origem = string.IsNullOrWhiteSpace(v.Origem) ? (trechos.OrderBy(t => t.PartidaPrev).FirstOrDefault()?.Origem ?? "") : v.Origem;
        v.Destino = string.IsNullOrWhiteSpace(v.Destino) ? (Foto().NomePlanta(v.PlantaId)) : v.Destino;
        Db.Viagens.Salvar(v, ator.Login);

        // trechos
        var existentes = Db.Trechos.Onde(t => t.ViagemId == v.Id);
        foreach (var velho in existentes.Where(e => !trechos.Any(t => t.Id == e.Id))) Db.Trechos.Apagar(velho.Id);
        var ordem = 0;
        foreach (var t in trechos.OrderBy(t => t.PartidaPrev ?? DateTime.MaxValue).ThenBy(t => t.Ordem))
        {
            t.ViagemId = v.Id; t.Ordem = ++ordem;
            if (t.PartidaPrev.HasValue && t.ChegadaPrev.HasValue && t.DuracaoFonte != "informada" && t.DuracaoFonte != "estimada")
            { t.DuracaoMin = (int)(t.ChegadaPrev.Value - t.PartidaPrev.Value).TotalMinutes; t.DuracaoFonte = "horarios"; }
            if (string.IsNullOrEmpty(t.Id)) t.Id = Repo<Trecho>.NovoId();
            t.TecnicoIds = Csv(Snapshot.Ids(t.TecnicoIds));
        }
        Db.Trechos.SalvarVarios(trechos, ator.Login);

        var atExist = Db.Atendimentos.Onde(a => a.ViagemId == v.Id);
        foreach (var velho in atExist.Where(e => !atends.Any(a => a.Id == e.Id))) Db.Atendimentos.Apagar(velho.Id);
        foreach (var a in atends)
        {
            a.ViagemId = v.Id; a.TecnicoIds = Csv(Snapshot.Ids(a.TecnicoIds));
            if (string.IsNullOrEmpty(a.ClienteId)) a.ClienteId = v.ClienteId;
            if (string.IsNullOrEmpty(a.ServicoId)) a.ServicoId = v.ServicoId;
            if (string.IsNullOrEmpty(a.Id)) a.Id = Repo<Atendimento>.NovoId();
        }
        Db.Atendimentos.SalvarVarios(atends, ator.Login);

        var acao = anterior is null ? "viagem.criar" : anterior.Status != v.Status
            ? (v.Status == Vocab.ViagemCancelada ? "viagem.cancelar" : "viagem.status") : "viagem.alterar";
        var pj = string.IsNullOrWhiteSpace(v.Projeto) ? "" : $" [proj. {v.Projeto}]";
        Auditar(ator, acao, "viagem", v.Id,
            anterior is null ? $"{v.Codigo}{pj} criada ({Vocab.Get(Vocab.StatusViagem, v.Status).Label})"
            : $"{v.Codigo}{pj}: {Vocab.Get(Vocab.StatusViagem, anterior.Status).Label} → {Vocab.Get(Vocab.StatusViagem, v.Status).Label}; {trechos.Count} trecho(s), {atends.Count} atendimento(s)");
        if (pedido.Count > 0)
            Auditar(ator, "viagem.autorizacao.pedir", "viagem", v.Id, $"{v.Codigo}{pj}: pedida autorização da HSA para {string.Join(", ", pedido.Select(id => Db.Tecnicos.Obter(id)?.Nome ?? id))} (fica como rascunho até a resposta)");
        return v;
    }

    // ------------------------------------------------ autorização da HSA
    /// <summary>Técnicos da HSA (Brasil) escalados na viagem.</summary>
    public List<string> TecnicosHsa(Viagem v) => Snapshot.Ids(v.TecnicoIds).Where(id => Db.Tecnicos.Obter(id) is { } t && Vocab.BuDe(t) == Vocab.BuPadrao).ToList();

    /// <summary>Quem lança a viagem sem ser da HSA e escala um técnico da HSA ainda não autorizado nesta viagem:
    /// a viagem fica como rascunho (não bloqueia a agenda do técnico) até a administradora da HSA autorizar.
    /// Devolve os técnicos que passaram a aguardar autorização (vazio = nada a pedir).</summary>
    private List<string> AplicarAutorizacaoHsa(Ator ator, Viagem v, Viagem? anterior)
    {
        // os campos da autorização só mudam por aqui e por ResponderAutorizacaoHsa (o formulário não os sobrescreve)
        v.AutHsa = anterior?.AutHsa ?? ""; v.AutHsaTecnicos = anterior?.AutHsaTecnicos ?? ""; v.AutHsaStatusPedido = anterior?.AutHsaStatusPedido ?? "";
        v.AutHsaSolicitadoPor = anterior?.AutHsaSolicitadoPor ?? ""; v.AutHsaSolicitadoEm = anterior?.AutHsaSolicitadoEm;
        v.AutHsaPor = anterior?.AutHsaPor ?? ""; v.AutHsaEm = anterior?.AutHsaEm; v.AutHsaMotivo = anterior?.AutHsaMotivo ?? "";
        var hsa = TecnicosHsa(v);
        if (hsa.Count == 0)
        {
            // não há mais técnico da HSA: nada a autorizar (um pedido pendente cai)
            if (v.AutHsa is "pendente" or "recusada") { v.AutHsa = ""; v.AutHsaStatusPedido = ""; }
            return new();
        }
        var autorizados = Snapshot.Ids(v.AutHsaTecnicos).ToHashSet();
        if (ator.EditaBu(Vocab.BuPadrao))
        {
            // quem é da HSA escala os técnicos dela sem pedir; um pedido pendente continua para a administradora responder
            if (v.AutHsa is "" or "autorizada") v.AutHsaTecnicos = Csv(autorizados.Concat(hsa));
            return new();
        }
        var novos = hsa.Where(id => !autorizados.Contains(id)).ToList();
        if (novos.Count == 0)
        {
            // todos os técnicos da HSA já estavam autorizados (ex.: tirou da viagem o que aguardava resposta)
            if (v.AutHsa is "pendente" or "recusada") { v.AutHsa = autorizados.Count > 0 ? "autorizada" : ""; v.AutHsaStatusPedido = ""; }
            return new();
        }
        // há técnico da HSA sem autorização: guarda o status desejado e segura a viagem como rascunho até a resposta
        var jaPendente = v.AutHsa == "pendente";
        if (v.Status is not (Vocab.ViagemRascunho or Vocab.ViagemCancelada)) v.AutHsaStatusPedido = v.Status;
        else if (!jaPendente) v.AutHsaStatusPedido = "";
        if (v.Status != Vocab.ViagemCancelada) v.Status = Vocab.ViagemRascunho;
        var jaPedidos = jaPendente && anterior is not null ? TecnicosHsa(anterior).Where(id => !autorizados.Contains(id)).ToHashSet() : new HashSet<string>();
        var pedido = novos.Where(id => !jaPedidos.Contains(id)).ToList();
        v.AutHsa = "pendente";
        if (pedido.Count > 0) { v.AutHsaSolicitadoPor = NomeDe(ator); v.AutHsaSolicitadoEm = DateTime.UtcNow; v.AutHsaPor = ""; v.AutHsaEm = null; v.AutHsaMotivo = ""; }
        return pedido;
    }

    /// <summary>Pode autorizar o uso de técnicos da HSA: usuária marcada como administradora da HSA;
    /// sem nenhuma marcada, o administrador que altera a HSA.</summary>
    public bool PodeAutorizarHsa(Ator ator)
    {
        if (!ator.EditaBu(Vocab.BuPadrao) || !ator.Pode(Perm.EditarViagens)) return false;
        var marcadas = Db.Usuarios.Onde(u => u.Ativo && u.AutorizaHsa);
        return marcadas.Count > 0 ? marcadas.Any(u => u.Id == ator.Login) : ator.Papel == Roles.Admin;
    }

    /// <summary>Viagens aguardando a autorização da HSA.</summary>
    public List<Viagem> AutorizacoesPendentes() => Db.Viagens.Onde(v => v.AutHsa == "pendente").OrderBy(v => v.AutHsaSolicitadoEm).ToList();

    /// <summary>A administradora da HSA autoriza (a viagem volta ao status que a outra BU pediu) ou recusa (fica como rascunho, com o motivo).
    /// Devolve um aviso quando autorizou mas não deu para aplicar o status pedido.</summary>
    public string? ResponderAutorizacaoHsa(Ator ator, string viagemId, bool autorizar, string? motivo)
    {
        if (!PodeAutorizarHsa(ator)) throw new UnauthorizedAccessException("Só a administradora da HSA autoriza o uso de técnicos da HSA.");
        var v = Db.Viagens.Obter(viagemId) ?? throw new ValidacaoException("Viagem não encontrada.");
        if (v.AutHsa != "pendente") throw new ValidacaoException("Esta viagem não está aguardando autorização.");
        motivo = (motivo ?? "").Trim();
        if (!autorizar && motivo.Length < 2) throw new ValidacaoException("Informe o motivo da recusa.");
        var hsa = TecnicosHsa(v);
        var nomes = string.Join(", ", hsa.Select(id => Db.Tecnicos.Obter(id)?.Nome ?? id));
        v.AutHsaPor = NomeDe(ator); v.AutHsaEm = DateTime.UtcNow; v.AutHsaMotivo = motivo;
        string? aviso = null;
        if (autorizar)
        {
            v.AutHsa = "autorizada"; v.AutHsaTecnicos = Csv(hsa);
            var pedido = v.AutHsaStatusPedido; v.AutHsaStatusPedido = "";
            if (pedido is not ("" or Vocab.ViagemRascunho) && v.Status == Vocab.ViagemRascunho)
            {
                var trechos = Db.Trechos.Onde(t => t.ViagemId == v.Id).ToList(); var atends = Db.Atendimentos.Onde(a => a.ViagemId == v.Id);
                var antes = v.Status; v.Status = pedido;
                var res = Validar(v, trechos, atends);
                if (res.Erros.Count > 0 || (pedido is Vocab.ViagemConfirmada or Vocab.ViagemAndamento && !res.PodeConfirmar))
                {
                    v.Status = antes;
                    aviso = $"Autorizada. A viagem continua como rascunho: não foi possível passar para {Vocab.Get(Vocab.StatusViagem, pedido).Label} (conflito ou pendência). Quem lançou pode ajustar e confirmar.";
                }
            }
        }
        else { v.AutHsa = "recusada"; v.AutHsaStatusPedido = ""; }
        Db.Viagens.Salvar(v, ator.Login);
        var pj = string.IsNullOrWhiteSpace(v.Projeto) ? "" : $" [proj. {v.Projeto}]";
        Auditar(ator, autorizar ? "viagem.autorizacao.ok" : "viagem.autorizacao.recusa", "viagem", v.Id,
            autorizar ? $"{v.Codigo}{pj}: HSA autorizou {nomes} ({Vocab.Get(Vocab.StatusViagem, v.Status).Label})" + (motivo == "" ? "" : $" — {motivo}")
                      : $"{v.Codigo}{pj}: HSA recusou {nomes} — {motivo}");
        return aviso;
    }

    /// <summary>Muda só o status (confirmar, iniciar, concluir, cancelar), reavaliando as regras.</summary>
    public Viagem AlterarStatusViagem(Ator ator, string viagemId, string novoStatus, string? motivo = null)
    {
        ator.Exigir(Perm.EditarViagens);
        var v = Db.Viagens.Obter(viagemId) ?? throw new ValidacaoException("Viagem não encontrada."); ExigirBu(ator, v);
        var trechos = Db.Trechos.Onde(t => t.ViagemId == viagemId).OrderBy(t => t.Ordem).ToList();
        var atends = Db.Atendimentos.Onde(a => a.ViagemId == viagemId);
        if (v.Status == Vocab.ViagemCancelada && novoStatus != Vocab.ViagemRascunho)
            throw new ValidacaoException("Uma viagem cancelada só pode voltar a rascunho.");
        v.Status = novoStatus;
        if (novoStatus == Vocab.ViagemCancelada && !string.IsNullOrWhiteSpace(motivo))
            v.Obs = string.IsNullOrWhiteSpace(v.Obs) ? $"Cancelada: {motivo}" : $"{v.Obs}\nCancelada: {motivo}";
        return SalvarViagem(ator, v, trechos, atends);
    }

    // ------------------------------------------------ quem participa da viagem
    /// <summary>Pode registrar o histórico, o feedback do serviço e mexer na lista de verificação: quem edita viagens
    /// ou o técnico escalado nesta viagem (o resto da viagem continua só para quem edita viagens).</summary>
    public bool PodeParticipar(Ator ator, Viagem v) => ator.EditaViagemBu(v) && (ator.Pode(Perm.EditarViagens) || (ator.Papel == Roles.Tecnico && !string.IsNullOrEmpty(ator.TecnicoId) && Snapshot.Ids(v.TecnicoIds).Contains(ator.TecnicoId)));

    /// <summary>Enxerga a viagem: quem vê a equipe ou o técnico escalado nela (sempre dentro das BUs da pessoa).</summary>
    public bool VeViagem(Ator ator, Viagem v) => EnxergaViagemBu(ator, v) && (
        ator.VeTodaEquipe || (ator.Papel == Roles.Tecnico && !string.IsNullOrEmpty(ator.TecnicoId) && Snapshot.Ids(v.TecnicoIds).Contains(ator.TecnicoId)));

    /// <summary>Enxerga a viagem pela BU: a BU da viagem (todos enxergam a HSA) ou um técnico escalado que a pessoa enxerga.</summary>
    public bool EnxergaViagemBu(Ator ator, Viagem? v) => v is not null && (ator.VeViagemBu(v) || Snapshot.Ids(v.TecnicoIds).Any(id => ator.VeTecnicoBu(Db.Tecnicos.Obter(id))));

    /// <summary>Altera a viagem: só quem é da BU dela.</summary>
    private static void ExigirBu(Ator ator, Viagem v)
    {
        if (!ator.EditaViagemBu(v)) throw new UnauthorizedAccessException($"Esta viagem é da BU {Vocab.BuDe(v)}: você pode consultar, mas não alterar.");
    }
    private void ExigirVerBu(Ator ator, Viagem v)
    {
        if (!EnxergaViagemBu(ator, v)) throw new UnauthorizedAccessException($"Esta viagem é da BU {Vocab.BuDe(v)}, que você não acessa.");
    }

    private Viagem ViagemParaParticipar(Ator ator, string viagemId)
    {
        var v = Db.Viagens.Obter(viagemId) ?? throw new ValidacaoException("Viagem não encontrada."); ExigirBu(ator, v);
        if (!PodeParticipar(ator, v)) throw new UnauthorizedAccessException($"O perfil {Roles.Label(ator.Papel)} não tem permissão para esta operação.");
        return v;
    }

    private string NomeDe(Ator ator) => Db.Usuarios.Obter(ator.Login)?.Nome is { Length: > 0 } n ? n : (string.IsNullOrWhiteSpace(ator.Nome) ? ator.Login : ator.Nome);

    // ------------------------------------------------ lista de verificação e responsável
    public List<Checklist.Item> MarcarItem(Ator ator, string viagemId, int indice, bool feito)
    {
        var v = ViagemParaParticipar(ator, viagemId);
        var l = Checklist.Ler(v.Checklist);
        if (indice < 0 || indice >= l.Count) throw new ValidacaoException("Item inexistente na lista de verificação.");
        l[indice].Feito = feito; l[indice].Por = feito ? NomeDe(ator) : ""; l[indice].Em = feito ? DateTime.UtcNow : null;
        v.Checklist = Checklist.Gravar(l); Db.Viagens.Salvar(v, ator.Login);
        Auditar(ator, "viagem.checklist", "viagem", v.Id, $"{v.Codigo}: \"{l[indice].Texto}\" {(feito ? "concluído" : "reaberto")} ({l.Count(i => i.Feito)}/{l.Count})");
        return l;
    }

    public List<Checklist.Item> AdicionarItemChecklist(Ator ator, string viagemId, string texto)
    {
        var v = ViagemParaParticipar(ator, viagemId);
        texto = string.Join(" ", (texto ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (texto.Length is < 2 or > 80) throw new ValidacaoException("Descreva o item (2 a 80 caracteres).");
        var l = Checklist.Ler(v.Checklist);
        if (l.Any(i => DocEngine.Norm(i.Texto) == DocEngine.Norm(texto))) throw new ValidacaoException("Este item já está na lista.");
        l.Add(new Checklist.Item { Texto = texto });
        v.Checklist = Checklist.Gravar(l); Db.Viagens.Salvar(v, ator.Login);
        Auditar(ator, "viagem.checklist", "viagem", v.Id, $"{v.Codigo}: item \"{texto}\" adicionado");
        return l;
    }

    public List<Checklist.Item> RemoverItemChecklist(Ator ator, string viagemId, int indice)
    {
        var v = ViagemParaParticipar(ator, viagemId);
        var l = Checklist.Ler(v.Checklist);
        if (indice < 0 || indice >= l.Count) throw new ValidacaoException("Item inexistente na lista de verificação.");
        var t = l[indice].Texto; l.RemoveAt(indice);
        v.Checklist = Checklist.Gravar(l); Db.Viagens.Salvar(v, ator.Login);
        Auditar(ator, "viagem.checklist", "viagem", v.Id, $"{v.Codigo}: item \"{t}\" removido");
        return l;
    }

    // ------------------------------------------------ e-mail da Ordem de Serviço
    public EmailOs.Rascunho RascunhoOs(Ator ator, string viagemId)
    {
        ator.Exigir(Perm.EditarViagens);
        var s = Foto(); var v = s.Viagem(viagemId) ?? throw new ValidacaoException("Viagem não encontrada."); ExigirBu(ator, v);
        var anexos = Db.Anexos.Onde(a => a.DonoTipo == "viagem" && a.DonoId == viagemId);
        return EmailOs.Montar(s, v, anexos, Tempo.ParaLocal(DateTime.UtcNow, s.FusoPadrao));
    }

    /// <summary>Guarda os textos editados (Hotel/Carro/Voo, Contato, Escopo, Informações, Cc) para o próximo envio.</summary>
    public void SalvarTextosOs(Ator ator, string viagemId, EmailOs.Rascunho r)
    {
        ator.Exigir(Perm.EditarViagens);
        var v = Db.Viagens.Obter(viagemId) ?? throw new ValidacaoException("Viagem não encontrada."); ExigirBu(ator, v);
        v.OsCc = r.Cc.Trim(); v.OsHotel = r.UsaHotel ? r.Hotel.Trim() : "-"; v.OsCarro = r.UsaCarro ? r.Carro.Trim() : "-"; v.OsVoo = r.UsaVoo ? r.Voo.Trim() : "-";
        v.OsContato = r.Contato.Trim(); v.OsEscopo = r.Escopo.Trim(); v.OsInfo = r.Info.Trim();
        Db.Viagens.Salvar(v, ator.Login);
    }

    /// <summary>Conteúdo dos documentos escolhidos da viagem (para anexar ao e-mail).</summary>
    public List<(string nome, string tipo, byte[] dados)> ArquivosDaViagem(Ator ator, string viagemId, IEnumerable<string> ids)
    {
        ator.Exigir(Perm.VerAnexosViagem);
        if (Db.Viagens.Obter(viagemId) is { } vb) ExigirBu(ator, vb);
        var res = new List<(string, string, byte[])>();
        foreach (var a in Db.Anexos.Onde(a => a.DonoTipo == "viagem" && a.DonoId == viagemId && ids.Contains(a.Id)))
        {
            using var st = Arquivos.Abrir(a) ?? throw new ValidacaoException($"Arquivo \"{a.NomeOriginal}\" não encontrado na pasta da base.");
            using var ms = new MemoryStream(); st.CopyTo(ms); res.Add((a.NomeOriginal, a.ContentType, ms.ToArray()));
        }
        return res;
    }

    public void RegistrarOs(Ator ator, string viagemId, EmailOs.Rascunho r, string como, bool marcarChecklist)
    {
        ator.Exigir(Perm.EditarViagens);
        var v = Db.Viagens.Obter(viagemId) ?? throw new ValidacaoException("Viagem não encontrada."); ExigirBu(ator, v);
        v.OsGeradoEm = DateTime.UtcNow; v.OsGeradoPor = Db.Usuarios.Obter(ator.Login)?.Nome is { Length: > 0 } n ? n : ator.Login;
        if (marcarChecklist)
        {
            var l = Checklist.Ler(v.Checklist);
            var it = l.FirstOrDefault(i => DocEngine.Norm(i.Texto) == DocEngine.Norm(Checklist.ItemOrdemServico));
            if (it is { Feito: false }) { it.Feito = true; it.Por = v.OsGeradoPor; it.Em = DateTime.UtcNow; v.Checklist = Checklist.Gravar(l); }
        }
        Db.Viagens.Salvar(v, ator.Login);
        Auditar(ator, "viagem.email", "viagem", v.Id, $"{v.Codigo}: e-mail da OS {como} para {r.Para} ({r.AnexoIds.Count} anexo(s)) — \"{r.Assunto}\"");
    }

    // ------------------------------------------------ histórico da viagem
    public List<NotaViagem> NotasDaViagem(Ator ator, string viagemId)
    {
        var v = Db.Viagens.Obter(viagemId) ?? throw new ValidacaoException("Viagem não encontrada."); ExigirVerBu(ator, v);
        if (!VeViagem(ator, v)) throw new UnauthorizedAccessException("Sem acesso a esta viagem.");
        return Db.NotasViagem.Onde(n => n.ViagemId == viagemId).OrderByDescending(n => n.Quando).ThenByDescending(n => n.EscritoEm).ToList();
    }

    public NotaViagem SalvarNota(Ator ator, NotaViagem n)
    {
        var v = ViagemParaParticipar(ator, n.ViagemId);
        n.Texto = (n.Texto ?? "").Trim();
        if (n.Texto.Length < 2) throw new ValidacaoException("Escreva o que aconteceu.");
        if (n.Texto.Length > 8000) throw new ValidacaoException("Texto muito longo (até 8.000 caracteres).");
        if (!Vocab.TiposNota.Any(t => t.Key == n.Tipo)) n.Tipo = "outro";
        if (n.Quando == default) n.Quando = DateTime.UtcNow;
        var ant = string.IsNullOrEmpty(n.Id) ? null : Db.NotasViagem.Obter(n.Id);
        if (ant is not null)
        {
            if (ant.ViagemId != v.Id) throw new ValidacaoException("Registro de outra viagem.");
            if (ant.Autor != ator.Login && ator.Papel != Roles.Admin) throw new UnauthorizedAccessException("Só quem escreveu (ou o administrador) altera este registro.");
            n.EscritoEm = ant.EscritoEm; n.Autor = ant.Autor; n.AutorNome = ant.AutorNome; n.EditadoEm = DateTime.UtcNow;
        }
        else { n.EscritoEm = DateTime.UtcNow; n.Autor = ator.Login; n.AutorNome = Db.Usuarios.Obter(ator.Login)?.Nome is { Length: > 0 } nm ? nm : ator.Login; }
        Db.NotasViagem.Salvar(n, ator.Login);
        var resumo = n.Texto.Length > 120 ? n.Texto[..120] + "…" : n.Texto;
        Auditar(ator, ant is null ? "viagem.historico" : "viagem.historico.editar", "viagem", v.Id, $"{v.Codigo}: {resumo}");
        return n;
    }

    public void ExcluirNota(Ator ator, string notaId)
    {
        var n = Db.NotasViagem.Obter(notaId) ?? throw new ValidacaoException("Registro não encontrado.");
        ViagemParaParticipar(ator, n.ViagemId);
        if (n.Autor != ator.Login && ator.Papel != Roles.Admin) throw new UnauthorizedAccessException("Só quem escreveu (ou o administrador) exclui este registro.");
        Db.NotasViagem.Apagar(n.Id);
        Auditar(ator, "viagem.historico.excluir", "viagem", n.ViagemId, $"Registro do histórico excluído: {(n.Texto.Length > 80 ? n.Texto[..80] + "…" : n.Texto)}");
    }

    /// <summary>Alterações automáticas da viagem (status, responsável, lista de verificação, e-mail, anexos…), para o histórico.</summary>
    public List<Auditoria> EventosDaViagem(string viagemId) =>
        Db.Auditorias.Onde(a => a.Entidade == "viagem" && a.EntidadeId == viagemId && !a.Acao.StartsWith("viagem.historico") && a.Acao != "anexo.visualizar" && a.Acao != "anexo.baixar")
            .OrderByDescending(a => a.Quando).ToList();

    // ------------------------------------------------ feedback do serviço
    public List<FeedbackViagem> FeedbacksDaViagem(Ator ator, string viagemId)
    {
        var v = Db.Viagens.Obter(viagemId) ?? throw new ValidacaoException("Viagem não encontrada."); ExigirVerBu(ator, v);
        if (!VeViagem(ator, v)) throw new UnauthorizedAccessException("Sem acesso a esta viagem.");
        return Db.FeedbacksViagem.Onde(f => f.ViagemId == viagemId).OrderByDescending(f => f.EscritoEm).ToList();
    }

    public List<Anexo> AnexosDoFeedback(string feedbackId) =>
        Db.Anexos.Onde(a => a.DonoTipo == "feedback" && a.DonoId == feedbackId).OrderBy(a => a.NomeOriginal).ToList();

    /// <summary>Grava o feedback do serviço. O texto pode ficar vazio quando o feedback é só o arquivo anexado
    /// (<paramref name="comAnexos"/>): nesse caso os anexos são enviados logo em seguida, para este registro.</summary>
    public FeedbackViagem SalvarFeedback(Ator ator, FeedbackViagem f, bool comAnexos = false)
    {
        var v = ViagemParaParticipar(ator, f.ViagemId);
        f.Texto = (f.Texto ?? "").Trim();
        var ant = string.IsNullOrEmpty(f.Id) ? null : Db.FeedbacksViagem.Obter(f.Id);
        var temAnexo = comAnexos || (ant is not null && AnexosDoFeedback(ant.Id).Count > 0);
        if (f.Texto.Length < 2 && !temAnexo) throw new ValidacaoException("Escreva o feedback do serviço ou anexe um arquivo.");
        if (f.Texto.Length > 8000) throw new ValidacaoException("Texto muito longo (até 8.000 caracteres).");
        if (ant is not null)
        {
            if (ant.ViagemId != v.Id) throw new ValidacaoException("Feedback de outra viagem.");
            if (ant.Autor != ator.Login && ator.Papel != Roles.Admin) throw new UnauthorizedAccessException("Só quem escreveu (ou o administrador) altera este feedback.");
            f.EscritoEm = ant.EscritoEm; f.Autor = ant.Autor; f.AutorNome = ant.AutorNome; f.EditadoEm = DateTime.UtcNow;
        }
        else { f.EscritoEm = DateTime.UtcNow; f.Autor = ator.Login; f.AutorNome = NomeDe(ator); f.EditadoEm = null; }
        Db.FeedbacksViagem.Salvar(f, ator.Login);
        var resumo = f.Texto.Length == 0 ? "(arquivo anexado)" : f.Texto.Length > 120 ? f.Texto[..120] + "…" : f.Texto;
        Auditar(ator, ant is null ? "viagem.feedback" : "viagem.feedback.editar", "viagem", v.Id, $"{v.Codigo}: feedback do serviço — {resumo}");
        return f;
    }

    // ------------------------------------------------ relatório do serviço (e-mail de encerramento da visita)
    private static string BuRelatorio(string? bu) => Vocab.BuValida(bu) ? bu! : Vocab.BuPadrao;

    /// <summary>Quem recebe o relatório do serviço numa viagem da BU. Cada BU tem os seus destinatários;
    /// a BU que ainda não tem os próprios (nunca salvos) usa os da BU padrão (HSA), como antes.</summary>
    public (string para, string paraVenda) DestinatariosRelatorio(string? bu = null)
    {
        var padrao = (Db.Cfg(RelatorioServico.CfgPara, RelatorioServico.ParaPadrao), Db.Cfg(RelatorioServico.CfgParaVenda, RelatorioServico.ParaVendaPadrao));
        var b = BuRelatorio(bu);
        return DestinatariosProprios(b) && b != Vocab.BuPadrao
            ? (Db.Cfg(RelatorioServico.CfgParaBu(b)), Db.Cfg(RelatorioServico.CfgParaVendaBu(b)))
            : padrao;
    }

    /// <summary>A BU já tem destinatários próprios (a BU padrão sempre tem).</summary>
    public bool DestinatariosProprios(string? bu) => BuRelatorio(bu) is var b && (b == Vocab.BuPadrao || Db.Cfg(RelatorioServico.CfgParaBu(b)) != "");

    public void SalvarDestinatariosRelatorio(Ator ator, string para, string paraVenda) => SalvarDestinatariosRelatorio(ator, Vocab.BuPadrao, para, paraVenda);

    /// <summary>Grava os destinatários de UMA BU: não mexe nos das outras.</summary>
    public void SalvarDestinatariosRelatorio(Ator ator, string bu, string para, string paraVenda)
    {
        ator.Exigir(Perm.Administrar);
        var b = BuRelatorio(bu);
        para = RelatorioServico.Juntar(para); paraVenda = RelatorioServico.Juntar(paraVenda);
        if (para == "") throw new ValidacaoException("Informe ao menos um e-mail para o relatório do serviço.");
        var inv = RelatorioServico.Invalidos(para + ";" + paraVenda);
        if (inv.Count > 0) throw new ValidacaoException("E-mail inválido: " + string.Join(", ", inv));
        Db.SetCfg(RelatorioServico.CfgParaBu(b), para, ator.Login);
        Db.SetCfg(RelatorioServico.CfgParaVendaBu(b), paraVenda, ator.Login);
        Auditar(ator, "config", "config", RelatorioServico.CfgParaBu(b), $"Destinatários do relatório do serviço ({b}): {para} · venda/ocorrência: {(paraVenda == "" ? "—" : paraVenda)}");
    }

    /// <summary>E-mail padrão do relatório do serviço para esta viagem e este desfecho.</summary>
    public RelatorioServico.Rascunho RascunhoRelatorio(Ator ator, string viagemId, string tipo, string texto = "")
    {
        var v = ViagemParaParticipar(ator, viagemId);
        if (RelatorioServico.DeKey(tipo) is null) throw new ValidacaoException("Escolha como terminou o serviço.");
        var (para, venda) = DestinatariosRelatorio(Vocab.BuDe(v));   // os da BU da viagem
        return RelatorioServico.Montar(v, tipo, texto, para, venda);
    }

    /// <summary>Guarda o relatório enviado como feedback do serviço (os arquivos são anexados a ele em seguida),
    /// marca o POWRA na lista de verificação se pedido e registra no histórico da viagem.
    /// Com <paramref name="feedbackId"/> (segundo envio do mesmo relatório) só atualiza o registro.</summary>
    public FeedbackViagem RegistrarRelatorio(Ator ator, string viagemId, RelatorioServico.Rascunho r, string como, bool marcarPowra, string? feedbackId = null)
    {
        var v = ViagemParaParticipar(ator, viagemId);
        var tipo = RelatorioServico.DeKey(r.Tipo) ?? throw new ValidacaoException("Escolha como terminou o serviço.");
        var texto = (r.Texto ?? "").Trim();
        if (RelatorioServico.PedeTexto(tipo.Key) && texto.Length < 5) throw new ValidacaoException(tipo.Key == RelatorioServico.Oportunidade ? "Descreva a oportunidade de venda." : "Descreva a ocorrência.");
        if (texto.Length > 8000) throw new ValidacaoException("Texto muito longo (até 8.000 caracteres).");
        var f = feedbackId is { Length: > 0 } ? Db.FeedbacksViagem.Obter(feedbackId) : null;
        if (f is not null && (f.ViagemId != v.Id || (f.Autor != ator.Login && ator.Papel != Roles.Admin))) f = null;
        var novo = f is null;
        f ??= new FeedbackViagem { ViagemId = v.Id, EscritoEm = DateTime.UtcNow, Autor = ator.Login, AutorNome = NomeDe(ator) };
        f.Tipo = tipo.Key; f.Texto = texto; f.Assunto = (r.Assunto ?? "").Trim(); f.EnviadoPara = RelatorioServico.Juntar(r.Para);
        f.Envio = string.IsNullOrEmpty(f.Envio) || f.Envio == como ? como : f.Envio + " · " + como;
        if (!novo) f.EditadoEm = DateTime.UtcNow;
        Db.FeedbacksViagem.Salvar(f, ator.Login);
        if (marcarPowra)
        {
            var l = Checklist.Ler(v.Checklist);
            var it = l.FirstOrDefault(i => DocEngine.Norm(i.Texto) == DocEngine.Norm(Checklist.ItemPowra));
            if (it is { Feito: false }) { it.Feito = true; it.Por = NomeDe(ator); it.Em = DateTime.UtcNow; v.Checklist = Checklist.Gravar(l); Db.Viagens.Salvar(v, ator.Login); }
        }
        Auditar(ator, "viagem.relatorio", "viagem", v.Id, $"{v.Codigo}: relatório do serviço ({tipo.Rotulo}) {como} para {f.EnviadoPara} — \"{f.Assunto}\"");
        return f;
    }

    public void ExcluirFeedback(Ator ator, string feedbackId)
    {
        var f = Db.FeedbacksViagem.Obter(feedbackId) ?? throw new ValidacaoException("Feedback não encontrado.");
        var v = ViagemParaParticipar(ator, f.ViagemId);
        if (f.Autor != ator.Login && ator.Papel != Roles.Admin) throw new UnauthorizedAccessException("Só quem escreveu (ou o administrador) exclui este feedback.");
        foreach (var a in AnexosDoFeedback(f.Id)) Arquivos.Remover(a);
        Db.FeedbacksViagem.Apagar(f.Id);
        Auditar(ator, "viagem.feedback.excluir", "viagem", v.Id, $"{v.Codigo}: feedback do serviço excluído");
    }

    /// <summary>Usuárias da equipe de controle (podem ser responsáveis por viagens e trocar entre si).</summary>
    public List<Usuario> EquipeControle() => Db.Usuarios.Todos().Where(u => u.Ativo && u.EquipeControle).OrderBy(u => u.Nome).ToList();

    public Viagem DefinirResponsavel(Ator ator, string viagemId, string login)
    {
        ator.Exigir(Perm.EditarViagens);
        var v = Db.Viagens.Obter(viagemId) ?? throw new ValidacaoException("Viagem não encontrada."); ExigirBu(ator, v);
        var antes = v.Responsavel;
        if (string.IsNullOrWhiteSpace(login)) { v.ResponsavelLogin = ""; v.Responsavel = ""; }
        else
        {
            var u = Db.Usuarios.Obter(login) ?? throw new ValidacaoException("Usuária não encontrada.");
            if (!u.Ativo) throw new ValidacaoException("Usuária inativa.");
            v.ResponsavelLogin = u.Id; v.Responsavel = string.IsNullOrWhiteSpace(u.Nome) ? u.Id : u.Nome;
        }
        Db.Viagens.Salvar(v, ator.Login);
        Auditar(ator, "viagem.responsavel", "viagem", v.Id, $"{v.Codigo}: responsável {(string.IsNullOrEmpty(antes) ? "—" : antes)} → {(string.IsNullOrEmpty(v.Responsavel) ? "—" : v.Responsavel)}");
        return v;
    }

    /// <summary>Exclui a viagem (qualquer status) com trechos, atendimentos e anexos. A ação fica no histórico.</summary>
    public void ExcluirViagem(Ator ator, string viagemId)
    {
        ator.Exigir(Perm.EditarViagens);
        var v = Db.Viagens.Obter(viagemId) ?? throw new ValidacaoException("Viagem não encontrada."); ExigirBu(ator, v);
        foreach (var t in Db.Trechos.Onde(t => t.ViagemId == viagemId)) Db.Trechos.Apagar(t.Id);
        foreach (var a in Db.Atendimentos.Onde(a => a.ViagemId == viagemId)) Db.Atendimentos.Apagar(a.Id);
        foreach (var an in Db.Anexos.Onde(a => a.DonoTipo == "viagem" && a.DonoId == viagemId)) Arquivos.Remover(an);
        foreach (var n in Db.NotasViagem.Onde(n => n.ViagemId == viagemId)) Db.NotasViagem.Apagar(n.Id);
        foreach (var f in Db.FeedbacksViagem.Onde(f => f.ViagemId == viagemId))
        {
            foreach (var an in AnexosDoFeedback(f.Id)) Arquivos.Remover(an);
            Db.FeedbacksViagem.Apagar(f.Id);
        }
        Db.Viagens.Apagar(viagemId);
        var proj = string.IsNullOrWhiteSpace(v.Projeto) ? "" : $" · projeto {v.Projeto}";
        Auditar(ator, "viagem.excluir", "viagem", viagemId, $"Viagem {v.Codigo}{proj} excluída (status {Vocab.Get(Vocab.StatusViagem, v.Status).Label})");
    }

    // ---------------------------------------------------- atendimento avulso
    public Atendimento SalvarAtendimentoAvulso(Ator ator, Atendimento a)
    {
        foreach (var tid in Snapshot.Ids(a.TecnicoIds)) ExigirTecnicoBu(ator, tid);
        ator.Exigir(Perm.EditarAgenda);
        var erros = new List<string>();
        var snap = Foto();
        if (Snapshot.Ids(a.TecnicoIds).Length == 0) erros.Add("Selecione o técnico.");
        if (snap.Planta(a.PlantaId) is null) erros.Add("Selecione a planta.");
        if (a.FimPrev <= a.IniPrev) erros.Add("O término deve ser posterior ao início.");
        if (erros.Count > 0) throw new ValidacaoException(erros);
        a.ViagemId = "";
        if (string.IsNullOrEmpty(a.ClienteId)) a.ClienteId = snap.Planta(a.PlantaId)!.ClienteId;
        var novo = string.IsNullOrEmpty(a.Id);

        // o gate de aptidão vale também aqui, quando o compromisso é firme
        if (a.Status is Vocab.ViagemConfirmada or Vocab.ViagemAndamento)
        {
            var hoje = DocEngine.Hoje(snap.FusoPadrao);
            var reqs = DocEngine.RequisitosDe(snap, new[] { a.ServicoId }, new[] { a.PlantaId });
            var bloq = new List<string>();
            foreach (var tid in Snapshot.Ids(a.TecnicoIds))
                if (snap.Tecnico(tid) is { } tec)
                    bloq.AddRange(DocEngine.Avaliar(snap, tec, reqs, a.IniPrev, a.FimPrev, hoje, snap.Planta(a.PlantaId)?.FusoHorario)
                        .Pendencias.Where(p => p.Bloqueia).Select(p => $"{tec.Nome} — {p.Motivo}"));
            if (bloq.Count > 0) throw new ValidacaoException(new[] { "Não é possível confirmar o atendimento:" }.Concat(bloq));
        }
        Db.Atendimentos.Salvar(a, ator.Login);
        Auditar(ator, novo ? "atendimento.criar" : "atendimento.alterar", "atendimento", a.Id, $"Atendimento em {snap.NomePlanta(a.PlantaId)} ({Vocab.Get(Vocab.StatusViagem, a.Status).Label})");
        return a;
    }

    public void ExcluirAtendimentoAvulso(Ator ator, string id)
    {
        ator.Exigir(Perm.EditarAgenda);
        var a = Db.Atendimentos.Obter(id) ?? throw new ValidacaoException("Atendimento não encontrado.");
        if (!string.IsNullOrEmpty(a.ViagemId)) throw new ValidacaoException("Este atendimento pertence a uma viagem: edite a viagem.");
        Db.Atendimentos.Apagar(id);
        Auditar(ator, "atendimento.excluir", "atendimento", id, "Atendimento avulso excluído");
    }

    // ---------------------------------------------------- indisponibilidades
    public Indisponibilidade SalvarIndisponibilidade(Ator ator, Indisponibilidade i)
    {
        ExigirTecnicoBu(ator, i.TecnicoId); if (!string.IsNullOrEmpty(i.Id)) ExigirTecnicoBu(ator, Db.Indisponibilidades.Obter(i.Id)?.TecnicoId);
        ator.Exigir(Perm.EditarAgenda);
        var erros = new List<string>();
        if (!Db.Tecnicos.Existe(i.TecnicoId)) erros.Add("Selecione o técnico.");
        if (!Vocab.TipoIndPadrao(i.Tipo) && !Vocab.LerTiposExtras(Db.Cfg(Vocab.CfgTiposCompromisso)).Any(t => t.Key == i.Tipo)) erros.Add("Tipo de compromisso inválido.");
        if (i.Fim <= i.Ini) erros.Add("O término deve ser posterior ao início.");
        if (erros.Count > 0) throw new ValidacaoException(erros);
        var novo = string.IsNullOrEmpty(i.Id);
        Db.Indisponibilidades.Salvar(i, ator.Login);
        Auditar(ator, novo ? "indisponibilidade.criar" : "indisponibilidade.alterar", "indisponibilidade", i.Id,
            $"{Vocab.RotuloInd(i.Tipo)} de {Db.Tecnicos.Obter(i.TecnicoId)?.Nome}: {Tempo.Hora(i.Ini, Db.FusoPadrao, null, true)} a {Tempo.Hora(i.Fim, Db.FusoPadrao, null, true)}");
        return i;
    }

    public void ExcluirIndisponibilidade(Ator ator, string id)
    {
        ExigirTecnicoBu(ator, Db.Indisponibilidades.Obter(id)?.TecnicoId);
        ator.Exigir(Perm.EditarAgenda);
        var i = Db.Indisponibilidades.Obter(id) ?? throw new ValidacaoException("Registro não encontrado.");
        Db.Indisponibilidades.Apagar(id);
        Auditar(ator, "indisponibilidade.excluir", "indisponibilidade", id, $"{i.Tipo} de {Db.Tecnicos.Obter(i.TecnicoId)?.Nome} removida");
    }

    // --------------------------------------------------------- reagendamento
    public sealed record SimulacaoReagendar(List<Conflito> Conflitos, List<string> Impedimentos, int TecnicosAfetados, string Descricao)
    {
        public bool Bloqueado => Impedimentos.Count > 0 || Conflitos.Any(c => c.Erro);
    }

    /// <summary>Calcula o efeito de mover um evento em "delta" SEM gravar nada.</summary>
    public SimulacaoReagendar SimularReagendar(Ator ator, string fonte, string fonteId, TimeSpan delta, bool viagemInteira)
    {
        var snap = Foto();
        var imp = new List<string>();
        if (!ator.Pode(Perm.EditarAgenda)) imp.Add("Seu perfil não pode reagendar.");
        string desc = ""; int afetados = 0;
        string? viagemId = null;
        if (fonte == "ind")
        {
            var i = snap.Indisp.FirstOrDefault(x => x.Id == fonteId);
            if (i is null) imp.Add("Registro não encontrado."); else { i.Ini += delta; i.Fim += delta; desc = "Indisponibilidade"; afetados = 1; }
        }
        else if (fonte == "atend")
        {
            var a = snap.Atendimentos.FirstOrDefault(x => x.Id == fonteId);
            if (a is null) { imp.Add("Atendimento não encontrado."); }
            else
            {
                viagemId = a.ViagemId; desc = "Atendimento"; afetados = Snapshot.Ids(a.TecnicoIds).Length;
                if (!viagemInteira || string.IsNullOrEmpty(viagemId)) { a.IniPrev += delta; a.FimPrev += delta; }
            }
        }
        else if (fonte == "trecho")
        {
            var t = snap.Trechos.FirstOrDefault(x => x.Id == fonteId);
            if (t is null) imp.Add("Trecho não encontrado.");
            else
            {
                viagemId = t.ViagemId; desc = "Trecho de viagem"; afetados = Math.Max(1, Snapshot.Ids(t.TecnicoIds).Length);
                if (!viagemInteira) { Deslocar(t, delta); }
            }
        }
        if (viagemId is not null && snap.Viagens.TryGetValue(viagemId, out var v))
        {
            if (v.Status is Vocab.ViagemConcluida or Vocab.ViagemCancelada)
                imp.Add($"A viagem {v.Codigo} está {Vocab.Get(Vocab.StatusViagem, v.Status).Label.ToLowerInvariant()} e não pode ser reagendada.");
            if (viagemInteira)
            {
                foreach (var t in snap.Trechos.Where(t => t.ViagemId == viagemId)) Deslocar(t, delta);
                foreach (var a in snap.Atendimentos.Where(a => a.ViagemId == viagemId)) { a.IniPrev += delta; a.FimPrev += delta; }
                desc = $"Viagem {v.Codigo} inteira"; afetados = Snapshot.Ids(v.TecnicoIds).Length;
            }
        }
        var eventos = AgendaEngine.Eventos(snap);
        var original = AgendaEngine.Eventos(Foto());
        var antes = AgendaEngine.Conflitos(snap, original).Select(Chave).ToHashSet();
        var novos = AgendaEngine.Conflitos(snap, eventos).Where(c => !antes.Contains(Chave(c))).ToList();
        return new SimulacaoReagendar(novos, imp, afetados, desc);
    }

    private static string Chave(Conflito c) => $"{c.TecnicoId}|{c.Tipo}|{c.A.FonteId}|{c.B.FonteId}";

    private static void Deslocar(Trecho t, TimeSpan d)
    {
        if (t.PartidaPrev.HasValue) t.PartidaPrev += d;
        if (t.ChegadaPrev.HasValue) t.ChegadaPrev += d;
    }

    public void Reagendar(Ator ator, string fonte, string fonteId, TimeSpan delta, bool viagemInteira, bool aceitarAvisos)
    {
        ator.Exigir(Perm.EditarAgenda);
        var vid = fonte == "trecho" ? Db.Trechos.Obter(fonteId)?.ViagemId : fonte == "ind" ? null : Db.Atendimentos.Obter(fonteId)?.ViagemId;
        if (!string.IsNullOrEmpty(vid) && Db.Viagens.Obter(vid) is { } vv) ExigirBu(ator, vv);
        var sim = SimularReagendar(ator, fonte, fonteId, delta, viagemInteira);
        if (sim.Impedimentos.Count > 0) throw new ValidacaoException(sim.Impedimentos);
        var erros = sim.Conflitos.Where(c => c.Erro).ToList();
        if (erros.Count > 0) throw new ValidacaoException(new[] { "O reagendamento gera conflito e não foi salvo:" }.Concat(erros.Select(c => c.Motivo)));
        if (sim.Conflitos.Count > 0 && !aceitarAvisos)
            throw new ValidacaoException(new[] { "O reagendamento gera avisos que precisam ser confirmados:" }.Concat(sim.Conflitos.Select(c => c.Motivo)));

        string resumo;
        if (fonte == "ind")
        {
            var i = Db.Indisponibilidades.Obter(fonteId)!; i.Ini += delta; i.Fim += delta;
            Db.Indisponibilidades.Salvar(i, ator.Login); resumo = $"Indisponibilidade de {Db.Tecnicos.Obter(i.TecnicoId)?.Nome} movida {Tempo.Duracao(delta)}";
        }
        else
        {
            string? viagemId = fonte == "atend" ? Db.Atendimentos.Obter(fonteId)?.ViagemId : Db.Trechos.Obter(fonteId)?.ViagemId;
            if (viagemInteira && !string.IsNullOrEmpty(viagemId))
            {
                var ts = Db.Trechos.Onde(t => t.ViagemId == viagemId); foreach (var t in ts) Deslocar(t, delta); Db.Trechos.SalvarVarios(ts, ator.Login);
                var ats = Db.Atendimentos.Onde(a => a.ViagemId == viagemId); foreach (var a in ats) { a.IniPrev += delta; a.FimPrev += delta; }
                Db.Atendimentos.SalvarVarios(ats, ator.Login);
                resumo = $"Viagem {Db.Viagens.Obter(viagemId)?.Codigo} reagendada ({(delta < TimeSpan.Zero ? "−" : "+")}{Tempo.Duracao(delta)})";
            }
            else if (fonte == "atend")
            {
                var a = Db.Atendimentos.Obter(fonteId)!; a.IniPrev += delta; a.FimPrev += delta; Db.Atendimentos.Salvar(a, ator.Login);
                resumo = $"Atendimento em {Foto().NomePlanta(a.PlantaId)} reagendado ({(delta < TimeSpan.Zero ? "−" : "+")}{Tempo.Duracao(delta)})";
            }
            else
            {
                var t = Db.Trechos.Obter(fonteId)!; Deslocar(t, delta); Db.Trechos.Salvar(t, ator.Login);
                resumo = $"Trecho {t.Origem}→{t.Destino} reagendado ({(delta < TimeSpan.Zero ? "−" : "+")}{Tempo.Duracao(delta)})";
            }
        }
        Auditar(ator, "agenda.reagendar", fonte, fonteId, resumo);
    }

    // ------------------------------------------------------ confirmar local
    public ConfirmacaoLocal ConfirmarLocal(Ator ator, string tecnicoId, string plantaId, string texto, double? lat, double? lon, string obs)
    {
        ExigirTecnicoBu(ator, tecnicoId);
        ator.Exigir(Perm.ConfirmarLocal, tecnicoId);
        var tec = Db.Tecnicos.Obter(tecnicoId) ?? throw new ValidacaoException("Técnico não encontrado.");
        // "na base": a posição vem SEMPRE do cadastro atual da base da BU do técnico ("em casa" não existe mais: vira a base)
        if (plantaId is ConfirmacaoLocal.Howden or ConfirmacaoLocal.Casa)
        {
            plantaId = ConfirmacaoLocal.Howden;
            if (string.IsNullOrWhiteSpace(texto)) texto = Foto().SedeDe(tec).Nome;
            lat = null; lon = null;
        }
        var planta = Db.Plantas.Obter(plantaId);
        if (planta is null && string.IsNullOrWhiteSpace(texto)) throw new ValidacaoException("Informe a planta ou descreva o local.");
        if (planta is not null && string.IsNullOrWhiteSpace(texto)) texto = Foto().NomePlanta(planta.Id);
        if ((lat.HasValue ^ lon.HasValue) || !(lat is null || Geo.CoordValida(lat, lon))) throw new ValidacaoException("Coordenadas inválidas.");
        var c = Db.Confirmacoes.Salvar(new ConfirmacaoLocal
        {
            TecnicoId = tecnicoId, PlantaId = plantaId, Texto = texto, Lat = lat ?? planta?.Lat, Lon = lon ?? planta?.Lon,
            Quando = DateTime.UtcNow, Por = ator.Nome, Origem = ator.Papel == Roles.Tecnico ? "tecnico" : "gestao", Obs = obs,
        }, ator.Login);
        Auditar(ator, "local.confirmar", "tecnico", tecnicoId, $"Local de {tec.Nome} confirmado: {texto}");
        return c;
    }

    // ---------------------------------------------------------- hash de senha
    public static (string hash, string salt) HashSenha(string senha)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var h = Rfc2898DeriveBytes.Pbkdf2(senha, salt, 100_000, HashAlgorithmName.SHA256, 32);
        return (Convert.ToBase64String(h), Convert.ToBase64String(salt));
    }

    public static bool ConferirSenha(Usuario u, string senha)
    {
        if (string.IsNullOrEmpty(u.Hash) || string.IsNullOrEmpty(u.Salt)) return false;
        var h = Rfc2898DeriveBytes.Pbkdf2(senha, Convert.FromBase64String(u.Salt), 100_000, HashAlgorithmName.SHA256, 32);
        return CryptographicOperations.FixedTimeEquals(h, Convert.FromBase64String(u.Hash));
    }
}

public sealed partial class Servicos
{
    /// <summary>Prévia (sem gravar) de um atendimento avulso: conflitos e aptidão dos técnicos.</summary>
    public (List<Conflito> conflitos, List<Aptidao> aptidoes) PreviaAtendimento(Atendimento a)
    {
        var snap = Foto();
        var cand = a.Copia<Atendimento>();
        if (string.IsNullOrEmpty(cand.Id)) cand.Id = "_prev";
        snap.Atendimentos.RemoveAll(x => x.Id == cand.Id);
        if (cand.FimPrev > cand.IniPrev) snap.Atendimentos.Add(cand);
        var conflitos = new List<Conflito>();
        if (cand.Status != Vocab.ViagemCancelada)
        {
            var ev = AgendaEngine.Eventos(snap);
            var meus = ev.Where(e => e.FonteId == cand.Id).Select(e => e.Id).ToHashSet();
            conflitos = AgendaEngine.Conflitos(snap, ev).Where(c => meus.Contains(c.A.Id) || meus.Contains(c.B.Id)).ToList();
        }
        var aptidoes = new List<Aptidao>();
        var hoje = DocEngine.Hoje(snap.FusoPadrao);
        var reqs = DocEngine.RequisitosDe(snap, new[] { cand.ServicoId }, new[] { cand.PlantaId });
        foreach (var tid in Snapshot.Ids(cand.TecnicoIds))
            if (snap.Tecnico(tid) is { } t && cand.FimPrev > cand.IniPrev)
                aptidoes.Add(DocEngine.Avaliar(snap, t, reqs, cand.IniPrev, cand.FimPrev, hoje, snap.Planta(cand.PlantaId)?.FusoHorario));
        return (conflitos, aptidoes);
    }

    public List<Conflito> PreviaIndisp(Indisponibilidade i)
    {
        var snap = Foto();
        var cand = i.Copia<Indisponibilidade>();
        if (string.IsNullOrEmpty(cand.Id)) cand.Id = "_prev";
        snap.Indisp.RemoveAll(x => x.Id == cand.Id);
        if (cand.Fim > cand.Ini) snap.Indisp.Add(cand);
        var ev = AgendaEngine.Eventos(snap);
        var meus = ev.Where(e => e.FonteId == cand.Id).Select(e => e.Id).ToHashSet();
        return AgendaEngine.Conflitos(snap, ev).Where(c => meus.Contains(c.A.Id) || meus.Contains(c.B.Id)).ToList();
    }
}
