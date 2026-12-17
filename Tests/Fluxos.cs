using Microsoft.Extensions.Configuration;
using ControleTecnico.Data;
using ControleTecnico.Logic;
using ControleTecnico.Models;
using Xunit;
using ControleTecnico.Components.Shared;

namespace ControleTecnico.Tests;

/// <summary>Cada teste usa uma pasta de dados própria (Parquet de verdade, em disco).</summary>
public sealed class Amb : IDisposable
{
    public string Dir = Path.Combine(Path.GetTempPath(), "ct_test_" + Guid.NewGuid().ToString("N"));
    public Db Db; public Armazenamento Arq; public Servicos Svc;
    public Ator Admin = new() { Login = "admin", Nome = "Admin", Papel = Roles.Admin };
    public Ator Gestao = new() { Login = "g", Nome = "Gestor", Papel = Roles.Gestao };
    public Ator Contr = new() { Login = "c", Nome = "Controladoria", Papel = Roles.Controladoria };
    public Ator Consulta = new() { Login = "q", Nome = "Consulta", Papel = Roles.Consulta };
    public Amb(bool demo = false)
    {
        Db = new Db(new ParquetStore(Dir)); Arq = new Armazenamento(Db); Svc = new Servicos(Db, Arq);
        if (demo) Seed.Demo(Db, Arq);
    }
    public void Dispose() { try { Directory.Delete(Dir, true); } catch { } }
    public static DateTime Fut(int dias, double h = 8) => DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(dias).AddHours(h), DateTimeKind.Utc);

    public Tecnico NovoTec(string nome = "Teste Um")
    {
        var t = Svc.SalvarTecnico(Admin, new Tecnico { Nome = nome, Cidade = "Campinas", Estado = "SP" });
        return t;
    }
    public Planta NovaPlanta(string nome = "Planta A", double lat = -23, double lon = -47)
    {
        var c = Svc.SalvarCliente(Admin, new Cliente { Nome = "Cli " + Guid.NewGuid().ToString("N")[..4] });
        return Svc.SalvarPlantaAsync(Admin, new Planta { ClienteId = c.Id, Nome = nome, Cidade = "X", Lat = lat, Lon = lon, GeoStatus = "manual" }, null).GetAwaiter().GetResult();
    }
}

public class AgendaTests
{
    [Fact]
    public void Viagem_confirmada_com_conflito_e_bloqueada_e_cancelamento_libera()
    {
        using var a = new Amb(); var t = a.NovoTec(); var p = a.NovaPlanta();
        var v1 = new Viagem { PlantaId = p.Id, ClienteId = p.ClienteId, TecnicoIds = t.Id, Status = Vocab.ViagemConfirmada };
        var at1 = new Atendimento { PlantaId = p.Id, IniPrev = Amb.Fut(3), FimPrev = Amb.Fut(5, 17), TecnicoIds = t.Id };
        var salva = a.Svc.SalvarViagem(a.Contr, v1, new(), new() { at1 });
        // segundo atendimento sobreposto, avulso e planejado => conflito de erro
        var prev = a.Svc.PreviaAtendimento(new Atendimento { PlantaId = p.Id, TecnicoIds = t.Id, IniPrev = Amb.Fut(4), FimPrev = Amb.Fut(4, 17), Status = Vocab.ViagemPlanejada });
        Assert.Contains(prev.conflitos, c => c.Erro && c.Tipo == "sobreposicao");
        // tentar confirmar viagem em conflito falha
        var v2 = new Viagem { PlantaId = p.Id, ClienteId = p.ClienteId, TecnicoIds = t.Id, Status = Vocab.ViagemConfirmada };
        var ex = Assert.Throws<ValidacaoException>(() => a.Svc.SalvarViagem(a.Contr, v2, new(), new() { new Atendimento { PlantaId = p.Id, IniPrev = Amb.Fut(4), FimPrev = Amb.Fut(4, 17), TecnicoIds = t.Id } }));
        Assert.Contains("confirmar", ex.Message);
        // cancelar a primeira libera a disponibilidade
        a.Svc.AlterarStatusViagem(a.Contr, salva.Id, Vocab.ViagemCancelada, "teste");
        var snap = a.Svc.Foto(); var ev = AgendaEngine.Eventos(snap);
        Assert.DoesNotContain(ev, e => e.ViagemId == salva.Id);
        var dias = AgendaEngine.Dias(snap, ev, t, Tempo.ParaLocal(Amb.Fut(3), snap.FusoPadrao).Date, Tempo.ParaLocal(Amb.Fut(3), snap.FusoPadrao).Date);
        Assert.NotEqual("ocupado", dias[0].Situacao);
    }

    [Fact]
    public void Rascunho_e_provisorio_e_nao_bloqueia()
    {
        using var a = new Amb(); var t = a.NovoTec(); var p = a.NovaPlanta();
        a.Svc.SalvarViagem(a.Contr, new Viagem { PlantaId = p.Id, ClienteId = p.ClienteId, TecnicoIds = t.Id, Status = Vocab.ViagemRascunho }, new(),
            new() { new Atendimento { PlantaId = p.Id, IniPrev = Amb.Fut(2), FimPrev = Amb.Fut(2, 17), TecnicoIds = t.Id } });
        var snap = a.Svc.Foto(); var ev = AgendaEngine.Eventos(snap);
        Assert.All(ev, e => Assert.True(e.Provisorio));
        var est = AgendaEngine.EstadoEm(snap, ev, snap.Tecnicos[t.Id], Amb.Fut(2, 10), DateTime.UtcNow);
        Assert.NotEqual(Vocab.OpAtendimento, est.Status);
        Assert.NotNull(est.Provisorio);
    }

    [Fact]
    public void Tecnico_sem_programacao_e_considerado_disponivel()
    {
        using var a = new Amb(); var t = a.NovoTec();
        var snap = a.Svc.Foto(); var ev = AgendaEngine.Eventos(snap);
        var est = AgendaEngine.EstadoEm(snap, ev, snap.Tecnicos[t.Id], DateTime.UtcNow, DateTime.UtcNow);
        Assert.Equal(Vocab.OpDisponivel, est.Status);
        Assert.False(est.AgendaMantida);
        Assert.Equal("howden", est.LocalFonte);      // fora de viagem: na base da BU
    }

    [Fact]
    public void Ferias_geram_status_e_conflito_com_atendimento()
    {
        using var a = new Amb(); var t = a.NovoTec(); var p = a.NovaPlanta();
        a.Svc.SalvarIndisponibilidade(a.Gestao, new Indisponibilidade { TecnicoId = t.Id, Tipo = Vocab.IndFerias, Ini = Amb.Fut(-1, 0), Fim = Amb.Fut(10, 0) });
        var snap = a.Svc.Foto(); var ev = AgendaEngine.Eventos(snap);
        Assert.Equal(Vocab.OpFerias, AgendaEngine.EstadoEm(snap, ev, snap.Tecnicos[t.Id], DateTime.UtcNow, DateTime.UtcNow).Status);
        var prev = a.Svc.PreviaAtendimento(new Atendimento { PlantaId = p.Id, TecnicoIds = t.Id, IniPrev = Amb.Fut(2), FimPrev = Amb.Fut(3), Status = Vocab.ViagemConfirmada });
        Assert.Contains(prev.conflitos, c => c.Erro);
    }

    [Fact]
    public void Troca_de_localidade_sem_trecho_sinaliza_verificacao()
    {
        using var a = new Amb(); var t = a.NovoTec(); var p1 = a.NovaPlanta("A", -23, -47); var p2 = a.NovaPlanta("B", -3, -38);
        a.Svc.SalvarAtendimentoAvulso(a.Gestao, new Atendimento { PlantaId = p1.Id, TecnicoIds = t.Id, IniPrev = Amb.Fut(2), FimPrev = Amb.Fut(2, 12), Status = Vocab.ViagemPlanejada });
        var prev = a.Svc.PreviaAtendimento(new Atendimento { PlantaId = p2.Id, TecnicoIds = t.Id, IniPrev = Amb.Fut(2, 14), FimPrev = Amb.Fut(2, 18), Status = Vocab.ViagemPlanejada });
        var c = Assert.Single(prev.conflitos);
        Assert.Equal("deslocamento", c.Tipo); Assert.Contains("verifique a viabilidade", c.Motivo);
    }

    [Fact]
    public void Viagem_internacional_preserva_instante_e_mostra_fuso()
    {
        using var a = new Amb(); var t = a.NovoTec();
        // 08:00 em Lisboa != 08:00 em São Paulo (offsets diferentes)
        var sp = Tempo.ParaUtc(new DateTime(2026, 10, 20, 8, 0, 0), "America/Sao_Paulo");
        var scl = Tempo.ParaUtc(new DateTime(2026, 10, 20, 8, 0, 0), "Europe/Lisbon");
        Assert.NotEqual(sp, scl);
        Assert.Contains("UTC", Tempo.Hora(scl, "Europe/Lisbon", "America/Sao_Paulo"));
        Assert.Equal(new DateTime(2026, 10, 20, 8, 0, 0), Tempo.ParaLocal(scl, "Europe/Lisbon"));
    }

    [Fact]
    public void Reagendar_valida_antes_de_salvar()
    {
        using var a = new Amb(); var t = a.NovoTec(); var p = a.NovaPlanta();
        var at = a.Svc.SalvarAtendimentoAvulso(a.Gestao, new Atendimento { PlantaId = p.Id, TecnicoIds = t.Id, IniPrev = Amb.Fut(2), FimPrev = Amb.Fut(2, 17), Status = Vocab.ViagemPlanejada });
        a.Svc.SalvarIndisponibilidade(a.Gestao, new Indisponibilidade { TecnicoId = t.Id, Tipo = Vocab.IndFolga, Ini = Amb.Fut(5, 0), Fim = Amb.Fut(6, 0) });
        var sim = a.Svc.SimularReagendar(a.Gestao, "atend", at.Id, TimeSpan.FromDays(3), false);
        Assert.True(sim.Bloqueado);
        Assert.Throws<ValidacaoException>(() => a.Svc.Reagendar(a.Gestao, "atend", at.Id, TimeSpan.FromDays(3), false, true));
        Assert.Equal(Amb.Fut(2), a.Db.Atendimentos.Obter(at.Id)!.IniPrev);   // nada foi salvo
        a.Svc.Reagendar(a.Gestao, "atend", at.Id, TimeSpan.FromDays(1), false, false);
        Assert.Equal(Amb.Fut(3), a.Db.Atendimentos.Obter(at.Id)!.IniPrev);
    }
}

public class DocumentoTests
{
    [Fact]
    public void Status_valido_proximo_vencido_semvenc()
    {
        var hoje = new DateTime(2026, 10, 8, 0, 0, 0, DateTimeKind.Utc); var al = new[] { 30, 60, 90 };
        Documento D(int? dias) => new() { Vencimento = dias is null ? null : hoje.AddDays(dias.Value), SemVencimento = dias is null };
        Assert.Equal(Vocab.DocValido, DocEngine.Status(D(200), hoje, al));
        Assert.Equal(Vocab.DocProximo, DocEngine.Status(D(45), hoje, al));
        Assert.Equal(Vocab.DocProximo, DocEngine.Status(D(0), hoje, al));
        Assert.Equal(Vocab.DocVencido, DocEngine.Status(D(-1), hoje, al));
        Assert.Equal(Vocab.DocSemVenc, DocEngine.Status(D(null), hoje, al));
        Assert.Equal(30, DocEngine.NivelAlerta(D(10), hoje, al)); Assert.Equal(60, DocEngine.NivelAlerta(D(45), hoje, al)); Assert.Null(DocEngine.NivelAlerta(D(200), hoje, al));
    }

    [Fact]
    public void Certificado_que_vence_durante_o_atendimento_bloqueia_confirmacao()
    {
        using var a = new Amb(); var t = a.NovoTec(); var p = a.NovaPlanta();
        var s = a.Svc.SalvarServico(a.Gestao, new Servico { Nome = "Prev" });
        a.Svc.SalvarRequisito(a.Gestao, new Requisito { Escopo = "servico", EscopoId = s.Id, Nome = "NR-10", Norma = "NR-10", Bloqueia = true });
        a.Svc.SalvarDocumento(a.Gestao, new Documento { TecnicoId = t.Id, Nome = "NR-10", Categoria = "Treinamento", Norma = "NR-10", Vencimento = Amb.Fut(4, 0) });
        Viagem V(string st) => new() { PlantaId = p.Id, ClienteId = p.ClienteId, ServicoId = s.Id, TecnicoIds = t.Id, Status = st };
        Atendimento At() => new() { PlantaId = p.Id, IniPrev = Amb.Fut(3), FimPrev = Amb.Fut(7, 17), TecnicoIds = t.Id };
        var ex = Assert.Throws<ValidacaoException>(() => a.Svc.SalvarViagem(a.Contr, V(Vocab.ViagemConfirmada), new(), new() { At() }));
        Assert.Contains("durante o atendimento", ex.Message);
        // como rascunho/planejada salva, mostrando a pendência
        var res = a.Svc.Validar(V(Vocab.ViagemPlanejada), new(), new() { At() });
        Assert.Contains(res.Aptidoes.SelectMany(x => x.Pendencias), pd => pd.Tipo == "vence_durante" && pd.Bloqueia);
        // renovar mantém histórico e libera a confirmação
        var atual = a.Db.Documentos.Onde(d => d.TecnicoId == t.Id).Single();
        var nova = a.Svc.Renovar(a.Gestao, atual.Id, new Documento { Nome = "NR-10", Categoria = "Treinamento", Norma = "NR-10", Vencimento = Amb.Fut(400, 0) });
        Assert.Equal(2, nova.Versao);
        Assert.Equal(2, a.Db.Documentos.Onde(d => d.RaizId == atual.RaizId).Count);
        Assert.False(a.Db.Documentos.Obter(atual.Id)!.Atual);
        a.Svc.SalvarViagem(a.Contr, V(Vocab.ViagemConfirmada), new(), new() { At() });
    }

    [Fact]
    public void Documento_vencido_e_ausente_e_requisito_apenas_alerta_nao_bloqueia()
    {
        using var a = new Amb(); var t = a.NovoTec(); var p = a.NovaPlanta();
        var s = a.Svc.SalvarServico(a.Gestao, new Servico { Nome = "Prev" });
        a.Svc.SalvarRequisito(a.Gestao, new Requisito { Escopo = "planta", EscopoId = p.Id, Nome = "ASO", Bloqueia = false });
        a.Svc.SalvarRequisito(a.Gestao, new Requisito { Escopo = "servico", EscopoId = s.Id, Nome = "NR-35", Bloqueia = true });
        a.Svc.SalvarDocumento(a.Gestao, new Documento { TecnicoId = t.Id, Nome = "NR-35", Categoria = "Treinamento", Vencimento = Amb.Fut(-3, 0) });
        var snap = a.Svc.Foto();
        var reqs = DocEngine.RequisitosDe(snap, new[] { s.Id }, new[] { p.Id });
        var ap = DocEngine.Avaliar(snap, snap.Tecnicos[t.Id], reqs, Amb.Fut(2), Amb.Fut(3), DocEngine.Hoje(snap.FusoPadrao));
        Assert.Contains(ap.Pendencias, x => x.Tipo == "vencido" && x.Bloqueia);
        Assert.Contains(ap.Pendencias, x => x.Tipo == "ausente" && !x.Bloqueia);
        Assert.True(ap.Bloqueado);
    }

    [Fact]
    public void Validacoes_de_anexo_formato_tamanho_e_conteudo()
    {
        Assert.Throws<ValidacaoException>(() => Armazenamento.Validar("x.exe", 10, new byte[] { 1, 2, 3, 4 }));
        Assert.Throws<ValidacaoException>(() => Armazenamento.Validar("x.pdf", 20L * 1024 * 1024, "%PDF"u8));
        Assert.Throws<ValidacaoException>(() => Armazenamento.Validar("x.pdf", 10, "MZ.."u8));   // extensão mente
        Armazenamento.Validar("x.pdf", 10, "%PDF-1"u8);
        Armazenamento.Validar("x.png", 10, new byte[] { 0x89, 0x50, 0x4E, 0x47 });
    }

    [Fact]
    public async Task Anexo_persiste_e_acesso_respeita_perfil()
    {
        using var a = new Amb(); var t = a.NovoTec();
        var d = a.Svc.SalvarDocumento(a.Gestao, new Documento { TecnicoId = t.Id, Nome = "ASO", Categoria = "Exame / saúde", SemVencimento = true });
        using var ms = new MemoryStream(Seed.PdfSimples("x", "y"));
        var an = await a.Svc.AnexarAsync(a.Gestao, "documento", d.Id, "aso.pdf", ms);
        Assert.True(a.Svc.PodeAcessar(a.Gestao, an)); Assert.True(a.Svc.PodeAcessar(a.Admin, an));
        Assert.False(a.Svc.PodeAcessar(a.Contr, an)); Assert.False(a.Svc.PodeAcessar(a.Consulta, an));
        Assert.False(a.Svc.PodeAcessar(new Ator { Papel = Roles.Tecnico, TecnicoId = "outro" }, an));
        Assert.True(a.Svc.PodeAcessar(new Ator { Papel = Roles.Tecnico, TecnicoId = t.Id }, an));
        using var s = a.Arq.Abrir(an)!; Assert.True(s.Length > 100);
        // "reabrir a aplicação": novo Db sobre a mesma pasta
        var db2 = new Db(new ParquetStore(a.Dir));
        Assert.Single(db2.Anexos.Todos()); Assert.Equal("ASO", db2.Documentos.Obter(d.Id)!.Nome);
    }
}

public class PermissaoTests
{
    [Fact]
    public void Papeis_sao_aplicados_no_servidor()
    {
        using var a = new Amb(); var t = a.NovoTec(); var p = a.NovaPlanta();
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarCliente(a.Consulta, new Cliente { Nome = "X" }));
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarTecnico(a.Contr, new Tecnico { Nome = "Y", Cidade = "Z" }));
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarViagem(a.Consulta, new Viagem(), new(), new()));
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarDocumento(a.Contr, new Documento { TecnicoId = t.Id, Nome = "n", SemVencimento = true }));
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarRequisito(a.Contr, new Requisito()));
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarConfig(a.Gestao, "30", "UTC", 24));
        var tecnico = new Ator { Login = "t", Papel = Roles.Tecnico, TecnicoId = t.Id };
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarViagem(tecnico, new Viagem(), new(), new()));
        a.Svc.SalvarDocumento(tecnico, new Documento { TecnicoId = t.Id, Nome = "Meu doc", Categoria = "Outro", SemVencimento = true });   // o próprio: permitido
        var outro = a.NovoTec("Outro");
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarDocumento(tecnico, new Documento { TecnicoId = outro.Id, Nome = "x", SemVencimento = true }));
        Assert.False(tecnico.VeTecnico(outro.Id)); Assert.False(a.Consulta.Pode(Perm.VerReservas)); Assert.True(a.Contr.Pode(Perm.VerReservas));
    }

    [Fact]
    public void Auditoria_registra_quem_e_quando()
    {
        using var a = new Amb(); var t = a.NovoTec(); var p = a.NovaPlanta();
        var v = a.Svc.SalvarViagem(a.Contr, new Viagem { PlantaId = p.Id, ClienteId = p.ClienteId, TecnicoIds = t.Id, Status = Vocab.ViagemRascunho }, new(), new());
        a.Svc.SalvarIndisponibilidade(a.Gestao, new Indisponibilidade { TecnicoId = t.Id, Tipo = Vocab.IndFolga, Ini = Amb.Fut(1, 0), Fim = Amb.Fut(2, 0) });
        a.Svc.SalvarDocumento(a.Gestao, new Documento { TecnicoId = t.Id, Nome = "d", Categoria = "Outro", SemVencimento = true });
        var log = a.Db.Auditorias.Todos();
        Assert.Contains(log, x => x.Acao == "viagem.criar" && x.Usuario == "c");
        Assert.Contains(log, x => x.Acao == "indisponibilidade.criar" && x.Usuario == "g");
        Assert.Contains(log, x => x.Acao == "documento.criar");
        Assert.All(log, x => Assert.NotEqual(default, x.Quando));
    }
}

public class ImportacaoTests
{
    private static ArquivoLido Csv(string texto) => Importador.Ler("t.csv", new MemoryStream(System.Text.Encoding.UTF8.GetBytes(texto)));

    [Fact]
    public void Importacao_invalida_explica_cada_linha_rejeitada()
    {
        using var a = new Amb(); var imp = new Importador(a.Db, a.Svc);
        var arq = Csv("Account;Country;City;State;Address1\n" +
                      "P1;Brasil;Campinas;SP;Rua A, 10\n" +
                      ";Brasil;Campinas;SP;Rua B, 11\n" +               // sem nome da planta
                      "P3;Brasil;;SP;Rua C, 12\n" +                     // sem cidade: entra com aviso
                      "P4;Peru;Lima;;\n" +
                      "P5;;Lima;;\n" +                                  // sem país: considera Brasil, com aviso
                      "P1;Brasil;Campinas;SP;Rua A, 10\n");             // duplicada no arquivo
        var map = Importador.SugerirMapeamento(arq.Cabecalhos);
        var linhas = imp.Analisar(arq, map);
        Assert.Equal(6, linhas.Count);
        Assert.Equal(new[] { false, true, false, false, false, true }, linhas.Select(l => l.Rejeitada).ToArray());   // sem nome e duplicada
        Assert.Contains(linhas[2].Avisos, w => w.Contains("Sem cidade"));                                          // cidade ausente NÃO rejeita
        Assert.Contains(linhas[4].Avisos, w => w.Contains("País não informado"));
        Assert.Contains(linhas[5].Erros, e => e.Contains("Duplicada"));
        var res = imp.Aplicar(a.Admin, linhas);
        Assert.Equal(4, res.Importadas); Assert.Equal(2, res.Rejeitadas.Count); Assert.Equal(0, res.ClientesCriados);
        Assert.All(res.Rejeitadas, r => Assert.False(string.IsNullOrWhiteSpace(r.motivo)));
        var p1 = a.Db.Plantas.Onde(p => p.Nome == "P1").Single();
        Assert.False(p1.TemCoord); Assert.Equal("pendente", p1.GeoStatus);       // sem coordenadas inventadas
        Assert.Contains("Brasil", p1.EnderecoCompleto); Assert.Equal("Rua A, 10", p1.Rua); Assert.Equal("", p1.ClienteId);
    }

    [Fact]
    public void Existente_mostra_diferencas_e_so_atualiza_quando_escolhido()
    {
        using var a = new Amb(); var imp = new Importador(a.Db, a.Svc);
        imp.Aplicar(a.Admin, imp.Analisar(Csv("Account;Country;City\nP1;Brasil;Campinas\n"), Importador.SugerirMapeamento(new() { "Account", "Country", "City" })));
        var arq = Csv("Account;Country;City\nP1;Brasil;Sorocaba\n");
        var linhas = imp.Analisar(arq, Importador.SugerirMapeamento(arq.Cabecalhos));
        Assert.True(linhas[0].Existente); Assert.Contains(linhas[0].Diferencas, d => d.Contains("Campinas") && d.Contains("Sorocaba"));
        linhas[0].Acao = AcaoImport.Ignorar;
        var r1 = imp.Aplicar(a.Admin, linhas); Assert.Equal(1, r1.Ignoradas);
        Assert.Equal("Campinas", a.Db.Plantas.Todos().Single().Cidade);
        linhas[0].Acao = AcaoImport.Atualizar; var r2 = imp.Aplicar(a.Admin, linhas); Assert.Equal(1, r2.Atualizadas);
        Assert.Equal("Sorocaba", a.Db.Plantas.Todos().Single().Cidade);
        Assert.Single(a.Db.Plantas.Todos());
    }

    [Fact]
    public void Planilha_modelo_xlsx_e_lida_de_volta_e_endereco_internacional_aceito()
    {
        using var ms = new MemoryStream(Importador.Modelo());
        var arq = Importador.Ler("modelo.xlsx", ms);
        Assert.True(arq.Linhas.Count >= 2);
        var map = Importador.SugerirMapeamento(arq.Cabecalhos);
        Assert.True(map.ContainsKey("planta") && map.ContainsKey("pais") && map.ContainsKey("cidade") && map.ContainsKey("estado") && map.ContainsKey("rua"));
        Assert.Equal(new[] { "Account", "Country", "City", "State", "Address1" }, arq.Cabecalhos.ToArray());
        using var a = new Amb(); var imp = new Importador(a.Db, a.Svc);
        var l = imp.Analisar(arq, map);
        var mex = l.Single(x => x.V["pais"] == "México"); Assert.Equal("Monterrey", mex.V["cidade"]); Assert.False(mex.Rejeitada); Assert.Equal("America/Mexico_City", mex.V["fuso"]);
    }

    [Fact]
    public void Arquivo_invalido_ou_vazio_e_recusado_com_mensagem()
    {
        Assert.Throws<ValidacaoException>(() => Importador.Ler("x.xlsx", new MemoryStream(new byte[] { 1, 2, 3 })));
        Assert.Throws<ValidacaoException>(() => Importador.Ler("x.csv", new MemoryStream()));
        Assert.Throws<ValidacaoException>(() => Importador.Ler("x.docx", new MemoryStream(new byte[] { 1 })));
        Assert.Throws<ValidacaoException>(() => Csv("Cliente;Planta\n"));
    }

    [Fact]
    public async Task Endereco_sem_coordenadas_salva_como_localizacao_pendente()
    {
        using var a = new Amb(); var c = a.Svc.SalvarCliente(a.Admin, new Cliente { Nome = "C" });
        var p = await a.Svc.SalvarPlantaAsync(a.Admin, new Planta { ClienteId = c.Id, Nome = "P", Cidade = "Lugar Nenhum", Pais = "Brasil" }, null);
        Assert.Equal("pendente", p.GeoStatus); Assert.Null(p.Lat);
        var p2 = a.Svc.CorrigirPosicao(a.Admin, p.Id, -10.5, -40.5);
        Assert.Equal("manual", p2.GeoStatus); Assert.Equal(-10.5, a.Db.Plantas.Obter(p.Id)!.Lat);
        Assert.Throws<ValidacaoException>(() => a.Svc.CorrigirPosicao(a.Admin, p.Id, 95, 0));
    }
}

public class DemoTests
{
    [Fact]
    public void Demo_cobre_todos_os_estados_e_cenarios()
    {
        using var a = new Amb(true);
        var snap = a.Svc.Foto(); var ev = AgendaEngine.Eventos(snap); var agora = DateTime.UtcNow;
        var estados = snap.Tecnicos.Values.Select(t => AgendaEngine.EstadoEm(snap, ev, t, agora, agora).Status).ToHashSet();
        Assert.Contains(Vocab.OpDisponivel, estados); Assert.Contains(Vocab.OpAtendimento, estados); Assert.Contains(Vocab.OpViagem, estados);
        Assert.Contains(Vocab.OpFerias, estados); Assert.Contains(Vocab.OpIndisponivel, estados);
        Assert.Contains(snap.Trechos, t => t.Modal == Vocab.ModalAviao); Assert.Contains(snap.Trechos, t => t.Modal == Vocab.ModalCarro);
        Assert.True(snap.Plantas.Values.GroupBy(p => p.ClienteId).Any(g => g.Count() > 1));
        var hoje = DocEngine.Hoje(snap.FusoPadrao);
        var st = DocEngine.Vencimentos(snap, hoje).Select(l => l.Status).ToHashSet();
        Assert.Contains(Vocab.DocValido, st); Assert.Contains(Vocab.DocProximo, st); Assert.Contains(Vocab.DocVencido, st);
        Assert.True(a.Db.Demo);
        Assert.Contains(AgendaEngine.Conflitos(snap, ev), c => c.Erro);                                   // conflito da demo
        Assert.Equal(2, a.Db.Documentos.Onde(d => d.RaizId == "d_c2").Count);                            // histórico de renovação
    }

    [Fact]
    public void Reabrir_a_aplicacao_encontra_dados_e_anexos()
    {
        using var a = new Amb(true);
        var db2 = new Db(new ParquetStore(a.Dir));
        Assert.Equal(a.Db.Tecnicos.Contar(), db2.Tecnicos.Contar()); Assert.Equal(a.Db.Anexos.Contar(), db2.Anexos.Contar());
        Assert.True(db2.Anexos.Contar() > 0);
        var arq2 = new Armazenamento(db2);
        Assert.All(db2.Anexos.Todos(), an => { using var s = arq2.Abrir(an); Assert.NotNull(s); });
    }

    [Fact]
    public void Visao_apta_e_livre_separa_agenda_de_documentos()
    {
        using var a = new Amb(true);
        var snap = a.Svc.Foto(); var ev = AgendaEngine.Eventos(snap);
        var pec = snap.Plantas["pl_pec"]; var serv = snap.Servicos["srv_prev"];
        var reqs = DocEngine.RequisitosDe(snap, new[] { serv.Id }, new[] { pec.Id });
        var marcos = snap.Tecnicos["tec_marcos"]; var hoje = DocEngine.Hoje(snap.FusoPadrao);
        var ap = DocEngine.Avaliar(snap, marcos, reqs, Amb.Fut(15), Amb.Fut(18, 17), hoje);
        Assert.False(ap.Apto);                                              // NR-33 ausente + NR-35 vence durante
        var dias = AgendaEngine.Dias(snap, ev, marcos, Tempo.ParaLocal(Amb.Fut(15), snap.FusoPadrao).Date, Tempo.ParaLocal(Amb.Fut(15), snap.FusoPadrao).Date);
        Assert.NotEqual("indisponivel", dias[0].Situacao);                  // agenda livre/provisória, mas sem aptidão documental
    }
}

public class BaseCompartilhadaTests
{
    private static string Nova() => Path.Combine(Path.GetTempPath(), "ct_share_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Duas_instancias_na_mesma_pasta_enxergam_as_gravacoes_uma_da_outra()
    {
        var share = Nova(); Repo<Tecnico>.SegundosEntreChecagens = 0;
        try
        {
            // dois "computadores": mesma pasta compartilhada, espelhos locais distintos
            var dbA = new Db(new ParquetStore(share, Nova(), forcarEspelho: true));
            var dbB = new Db(new ParquetStore(share, Nova(), forcarEspelho: true));
            Assert.Empty(dbB.Tecnicos.Todos());
            dbA.Tecnicos.Salvar(new Tecnico { Id = "t1", Nome = "Ana", Cidade = "X" });
            Assert.Equal("Ana", dbB.Tecnicos.Obter("t1")!.Nome);           // B vê o que A gravou
            var t = dbB.Tecnicos.Obter("t1")!; t.Nome = "Ana Maria"; dbB.Tecnicos.Salvar(t);
            Assert.Equal("Ana Maria", dbA.Tecnicos.Obter("t1")!.Nome);     // e vice-versa
            dbA.Tecnicos.Apagar("t1");
            Assert.Null(dbB.Tecnicos.Obter("t1"));
            // reabrir em uma terceira máquina
            Assert.Empty(new Db(new ParquetStore(share, Nova(), true)).Tecnicos.Todos());
        }
        finally { Repo<Tecnico>.SegundosEntreChecagens = 3; try { Directory.Delete(share, true); } catch { } }
    }

    [Fact]
    public void Modo_VPN_le_da_copia_local_sem_rede_e_atualiza_em_segundo_plano()
    {
        var share = Nova(); var espB = Nova();
        Repo<Tecnico>.SincronizarEmSegundoPlano = true;
        try
        {
            var dbA = new Db(new ParquetStore(share, Nova(), forcarEspelho: true));
            dbA.Tecnicos.Salvar(new Tecnico { Id = "t1", Nome = "Ana", Cidade = "X" });
            // B abre pela primeira vez: sem cópia local, busca da rede uma vez
            var dbB = new Db(new ParquetStore(share, espB, forcarEspelho: true));
            Assert.Equal("Ana", dbB.Tecnicos.Obter("t1")!.Nome);
            // A grava de novo: B continua lendo a memória (sem ir à rede) até a conferência em segundo plano
            dbA.Tecnicos.Salvar(new Tecnico { Id = "t2", Nome = "Bia", Cidade = "Y" });
            Assert.Null(dbB.Tecnicos.Obter("t2"));
            Assert.True(dbB.Tecnicos.ConferirRede());
            Assert.Equal("Bia", dbB.Tecnicos.Obter("t2")!.Nome);
            Assert.False(dbB.Tecnicos.ConferirRede());                       // nada mudou: não recarrega
            // o que B grava aparece para B na hora
            dbB.Tecnicos.Salvar(new Tecnico { Id = "t3", Nome = "Caio", Cidade = "Z" });
            Assert.Equal(3, dbB.Tecnicos.Todos().Count);
            // reabrir B com a cópia local: abre sem precisar da rede (pasta compartilhada fora do ar)
            Directory.Move(share, share + "_off");
            var dbB2 = new Db(new ParquetStore(share + "_off", espB, forcarEspelho: true));
            Directory.Move(share + "_off", share);
            var dbB3 = new Db(new ParquetStore(share, espB, forcarEspelho: true));
            Assert.Equal(3, dbB3.Tecnicos.Todos().Count);
            // número sequencial (Recarregar) sempre confere a rede
            dbA.Tecnicos.Salvar(new Tecnico { Id = "t4", Nome = "Duda", Cidade = "W" });
            dbB3.Tecnicos.Recarregar();
            Assert.Equal(4, dbB3.Tecnicos.Todos().Count);
        }
        finally { Repo<Tecnico>.SincronizarEmSegundoPlano = false; try { Directory.Delete(share, true); } catch { } }
    }

    [Fact]
    public void Compactacao_preserva_dados_move_antigos_para_historico_e_nao_deixa_tmp()
    {
        var share = Nova(); Repo<Tecnico>.SegundosEntreChecagens = 0;
        try
        {
            var store = new ParquetStore(share, Nova(), true); var db = new Db(store);
            for (var i = 0; i < 6; i++) db.Tecnicos.Salvar(new Tecnico { Id = "t" + (i % 3), Nome = "v" + i, Cidade = "X" });
            db.Tecnicos.Apagar("t2");
            Assert.True(store.FileCount("tecnicos") >= 7);
            store.Compact("tecnicos");
            Assert.Equal(1, store.FileCount("tecnicos"));
            Assert.Equal(2, db.Tecnicos.Todos().Count);
            Assert.Equal("v3", db.Tecnicos.Obter("t0")!.Nome);
            Assert.True(Directory.GetFiles(Path.Combine(share, "_historico", "tecnicos"), "*.parquet", SearchOption.AllDirectories).Length >= 7);
            Assert.Empty(Directory.GetFiles(Path.Combine(share, "tecnicos"), "*.tmp"));
            Assert.Empty(Directory.GetFiles(Path.Combine(share, "_locks")));        // trava liberada
            var outra = new Db(new ParquetStore(share, Nova(), true));
            Assert.Equal(2, outra.Tecnicos.Todos().Count);
        }
        finally { Repo<Tecnico>.SegundosEntreChecagens = 3; try { Directory.Delete(share, true); } catch { } }
    }

    [Fact]
    public void Trava_de_compactacao_impede_duas_maquinas_ao_mesmo_tempo()
    {
        var share = Nova();
        try
        {
            var store = new ParquetStore(share); var db = new Db(store);
            db.Tecnicos.Salvar(new Tecnico { Id = "a", Nome = "a", Cidade = "X" }); db.Tecnicos.Salvar(new Tecnico { Id = "b", Nome = "b", Cidade = "X" });
            Directory.CreateDirectory(Path.Combine(share, "_locks"));
            using var fs = new FileStream(Path.Combine(share, "_locks", "compactar_tecnicos.lock"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            Assert.Equal(2, store.Compact("tecnicos"));                                // outra máquina compactando: nada acontece
            Assert.Equal(2, store.FileCount("tecnicos"));
        }
        finally { try { Directory.Delete(share, true); } catch { } }
    }

    [Fact]
    public void Diagnostico_testa_leitura_e_escrita_e_pasta_inacessivel_falha_com_mensagem()
    {
        var share = Nova();
        try
        {
            var d = new ParquetStore(share).Diagnosticar(); Assert.True(d.Ok && d.Escrita && d.Leitura);
            Assert.Empty(Directory.GetFiles(share, "_sonda_*"));
            // caminho impossível (arquivo no lugar da pasta) -> erro claro, sem criar outro lugar
            var arq = Path.Combine(share, "arquivo.txt"); File.WriteAllText(arq, "x");
            var ex = Assert.Throws<InvalidOperationException>(() => new ParquetStore(Path.Combine(arq, "sub")));
            Assert.Contains("Não foi possível acessar a pasta de dados", ex.Message);
        }
        finally { try { Directory.Delete(share, true); } catch { } }
    }

    [Fact]
    public async Task Anexos_ficam_na_pasta_compartilhada_e_remocao_vai_para_historico()
    {
        var share = Nova();
        try
        {
            var db = new Db(new ParquetStore(share, Nova(), true)); var arq = new Armazenamento(db);
            var svc = new Servicos(db, arq); var adm = new Ator { Login = "a", Nome = "A", Papel = Roles.Admin };
            var t = svc.SalvarTecnico(adm, new Tecnico { Nome = "T", Cidade = "X" });
            var d = svc.SalvarDocumento(adm, new Documento { TecnicoId = t.Id, Nome = "Doc", SemVencimento = true });
            var an = await svc.AnexarAsync(adm, "documento", d.Id, "a.pdf", new MemoryStream(Seed.PdfSimples("t", "r")));
            Assert.True(File.Exists(Path.Combine(share, "arquivos", an.Chave.Replace('/', Path.DirectorySeparatorChar))));
            Assert.Empty(Directory.GetFiles(Path.Combine(share, "arquivos"), "*.tmp", SearchOption.AllDirectories));
            svc.RemoverAnexo(adm, an.Id);
            Assert.False(File.Exists(Path.Combine(share, "arquivos", an.Chave.Replace('/', Path.DirectorySeparatorChar))));
            Assert.Single(Directory.GetFiles(Path.Combine(share, "_historico", "arquivos"), "*.bin", SearchOption.AllDirectories));
        }
        finally { try { Directory.Delete(share, true); } catch { } }
    }

    [Fact]
    public void Base_real_nao_pode_ser_apagada_pela_tela()
    {
        var share = Nova();
        try
        {
            var db = new Db(new ParquetStore(share)); var svc = new Servicos(db, new Armazenamento(db)); var adm = new Ator { Papel = Roles.Admin };
            Assert.False(db.Demo);
            Assert.Throws<ValidacaoException>(() => svc.LimparDadosOperacionais(adm));
            Assert.Throws<ValidacaoException>(() => svc.RecarregarDemo(adm));
        }
        finally { try { Directory.Delete(share, true); } catch { } }
    }

    [Fact]
    public void Codigos_de_viagem_nao_repetem_entre_maquinas()
    {
        var share = Nova(); Repo<Tecnico>.SegundosEntreChecagens = 0;
        try
        {
            var adm = new Ator { Login = "a", Nome = "A", Papel = Roles.Admin };
            var dbA = new Db(new ParquetStore(share, Nova(), true)); var dbB = new Db(new ParquetStore(share, Nova(), true));
            var sa = new Servicos(dbA, new Armazenamento(dbA)); var sb = new Servicos(dbB, new Armazenamento(dbB));
            var t = sa.SalvarTecnico(adm, new Tecnico { Nome = "T", Cidade = "X" });
            var v1 = sa.SalvarViagem(adm, new Viagem { TecnicoIds = t.Id, PlantaId = "", Status = Vocab.ViagemRascunho }, new(), new());
            var v2 = sb.SalvarViagem(adm, new Viagem { TecnicoIds = t.Id, PlantaId = "", Status = Vocab.ViagemRascunho }, new(), new());
            Assert.NotEqual(v1.Codigo, v2.Codigo);
        }
        finally { Repo<Tecnico>.SegundosEntreChecagens = 3; try { Directory.Delete(share, true); } catch { } }
    }
}

public class ImportacaoTecnicosTests
{
    private static ArquivoLido Csv(string t) => Importador.Ler("t.csv", new MemoryStream(System.Text.Encoding.UTF8.GetBytes(t)));

    [Fact]
    public void Importa_somente_nomes_valida_e_nao_duplica()
    {
        using var a = new Amb(); var imp = new ImportadorTecnicos(a.Db, a.Svc);
        var arq = Csv("Nome\nAna  Souza\nBruno Lima\n \nana souza\nCaio Reis\n");
        var map = ImportadorTecnicos.SugerirMapeamento(arq.Cabecalhos);
        var l = imp.Analisar(arq, map);
        Assert.Equal(4, l.Count);                                           // linha em branco é descartada na leitura
        Assert.Contains(l[2].Erros, e => e.Contains("repetido"));          // "ana souza" repete "Ana Souza"
        var r = imp.Aplicar(a.Admin, l);
        Assert.Equal(3, r.Importadas); Assert.Single(r.Rejeitadas);
        var ana = a.Db.Tecnicos.Onde(t => t.Nome == "Ana Souza").Single();
        Assert.Equal("", ana.Cidade); Assert.True(ana.Ativo); Assert.Equal("08:00", ana.JornadaInicio); Assert.Equal("1,2,3,4,5", ana.DiasUteis);
        Assert.Contains(a.Db.Auditorias.Todos(), x => x.Acao == "importacao.tecnicos");
        // reimportar: todos já cadastrados -> ignorados, nada duplica
        var l2 = imp.Analisar(arq, map);
        Assert.All(l2.Where(x => !x.Rejeitada), x => { Assert.True(x.Existente); Assert.Equal(AcaoImport.Ignorar, x.Acao); });
        var r2 = imp.Aplicar(a.Admin, l2); Assert.Equal(0, r2.Importadas); Assert.Equal(3, a.Db.Tecnicos.Contar());
        // homônimo só se pedido explicitamente
        l2[0].Acao = AcaoImport.Criar; Assert.Equal(1, imp.Aplicar(a.Admin, l2).Importadas); Assert.Equal(4, a.Db.Tecnicos.Contar());
    }

    [Fact]
    public void Tecnico_so_com_nome_pode_ser_completado_na_ficha_sem_cidade()
    {
        using var a = new Amb(); var imp = new ImportadorTecnicos(a.Db, a.Svc);
        var arq = Csv("Nome\nAna\n"); imp.Aplicar(a.Admin, imp.Analisar(arq, ImportadorTecnicos.SugerirMapeamento(arq.Cabecalhos)));
        var t = a.Db.Tecnicos.Todos().Single(); t.EspecialidadeIds = "x"; a.Svc.SalvarTecnico(a.Gestao, t);   // salvar sem cidade é permitido
        t.Cidade = "Campinas"; t.Estado = "SP"; a.Svc.SalvarTecnico(a.Gestao, t);
        Assert.Equal("Campinas/SP", a.Db.Tecnicos.Obter(t.Id)!.OrigemHabitual);
    }

    [Fact]
    public void Modelo_sem_titulo_reconhecivel_e_permissao()
    {
        var arq = Importador.Ler("m.xlsx", new MemoryStream(ImportadorTecnicos.Modelo()));
        Assert.Equal(new[] { "Nome" }, arq.Cabecalhos.ToArray());
        var map = ImportadorTecnicos.SugerirMapeamento(arq.Cabecalhos);
        using var a = new Amb(); var imp = new ImportadorTecnicos(a.Db, a.Svc);
        Assert.Equal(2, imp.Analisar(arq, map).Count);
        Assert.Throws<UnauthorizedAccessException>(() => imp.Aplicar(a.Contr, imp.Analisar(arq, map)));
        Assert.Equal(0, ImportadorTecnicos.SugerirMapeamento(new() { "Funcionário" })["nome"]);   // primeira coluna
    }
}

public class PlantasPlanilhaSimplesTests
{
    private static ArquivoLido Csv(string t) => Importador.Ler("t.csv", new MemoryStream(System.Text.Encoding.UTF8.GetBytes(t)));

    [Fact]
    public void Planilha_de_5_colunas_sem_cliente_e_sem_cidade_e_aceita()
    {
        using var a = new Amb(); var imp = new Importador(a.Db, a.Svc);
        var arq = Csv("Account;Country;City;State;Address1\nPlanta A;Brasil;Campinas;SP;Av. X, 10\nPlanta B;Chile;;Antofagasta;\nPlanta C;Peru;;;\n");
        var map = Importador.SugerirMapeamento(arq.Cabecalhos);
        var l = imp.Analisar(arq, map);
        Assert.All(l, x => Assert.False(x.Rejeitada));
        Assert.Contains(l[1].Avisos, w => w.Contains("Sem cidade")); Assert.Contains(l[2].Avisos, w => w.Contains("Sem cidade"));
        var r = imp.Aplicar(a.Admin, l);
        Assert.Equal(3, r.Importadas); Assert.Equal(0, r.ClientesCriados);
        var pa = a.Db.Plantas.Onde(p => p.Nome == "Planta A").Single();
        Assert.Equal("", pa.ClienteId); Assert.Equal("Av. X, 10", pa.Rua); Assert.Equal("Campinas", pa.Cidade); Assert.Equal("SP", pa.Estado); Assert.Equal("pendente", pa.GeoStatus);
        Assert.Equal("Planta A", a.Svc.Foto().NomePlanta(pa.Id));        // sem cliente: o nome é o que se seleciona
        // reimportar: reconhecida pelo nome, idêntica
        var l2 = imp.Analisar(arq, map); Assert.All(l2, x => { Assert.True(x.Existente); Assert.Equal(AcaoImport.Ignorar, x.Acao); });
    }

    [Fact]
    public void Sem_titulos_reconheciveis_vale_a_ordem_das_colunas()
    {
        var map = Importador.SugerirMapeamento(new() { "Col A", "Col B", "Col C", "Col D", "Col E" });
        Assert.Equal(0, map["planta"]); Assert.Equal(1, map["pais"]); Assert.Equal(2, map["cidade"]); Assert.Equal(3, map["estado"]); Assert.Equal(4, map["rua"]);
    }

    [Fact]
    public void Planta_sem_cidade_marca_a_viagem_e_completar_grava_no_cadastro()
    {
        using var a = new Amb(); var t = a.NovoTec();
        var p = a.Db.Plantas.Salvar(new Planta { Nome = "Planta Sem Cidade", Pais = "Brasil" });
        var v = new Viagem { PlantaId = p.Id, TecnicoIds = t.Id, Status = Vocab.ViagemPlanejada };
        var res = a.Svc.Validar(v, new(), new());
        Assert.Contains(p.Id, res.PlantasSemCidade); Assert.Contains(res.Erros, e => e.Contains("não tem cidade"));
        Assert.Throws<ValidacaoException>(() => a.Svc.CompletarLocalAsync(a.Admin, p.Id, "Brasil", "SP", "  ", "", null).GetAwaiter().GetResult());
        var ok = a.Svc.CompletarLocalAsync(a.Admin, p.Id, "Brasil", "SP", "Campinas", "Rua Y, 5", null).GetAwaiter().GetResult();
        Assert.Equal("Campinas", a.Db.Plantas.Obter(p.Id)!.Cidade); Assert.Equal("SP", ok.Estado); Assert.Contains("Campinas", ok.EnderecoCompleto);
        Assert.Empty(a.Svc.Validar(v, new(), new()).PlantasSemCidade);
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.CompletarLocalAsync(a.Consulta, p.Id, "", "", "X", "", null).GetAwaiter().GetResult());
    }
}

public class GeocodificacaoCascataTests
{
    private sealed class Fake : HttpMessageHandler
    {
        public List<string> Chamadas = new(); public Func<Dictionary<string, string>, bool> Acha = _ => false;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var q = System.Web.HttpUtility.ParseQueryString(req.RequestUri!.Query).AllKeys.Where(k => k is not null).ToDictionary(k => k!, k => System.Web.HttpUtility.ParseQueryString(req.RequestUri!.Query)[k]!);
            var nivel = q.ContainsKey("street") ? "endereco" : q.ContainsKey("q") ? "livre" : q.ContainsKey("postalcode") ? "cep" : q.ContainsKey("city") ? "cidade" : q.ContainsKey("state") ? "estado" : "pais";
            Chamadas.Add(nivel);
            var corpo = Acha(q) ? "[{\"lat\":\"-23.5\",\"lon\":\"-47.4\",\"display_name\":\"Local " + nivel + "\"}]" : "[]";
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(corpo) });
        }
    }
    private sealed class Fab : IHttpClientFactory { public HttpMessageHandler H = null!; public HttpClient CreateClient(string name) => new(H); }
    private static (Geocoder g, Fake f) Novo(Func<Dictionary<string, string>, bool> acha, string contato = "ti@x.com", string ativo = "true")
    {
        var f = new Fake { Acha = acha };
        var cfg = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Geocoding:Contato"] = contato, ["Geocoding:Ativo"] = ativo, ["Geocoding:IntervaloMs"] = "0", ["Geocoding:PhotonUrl"] = "" }).Build();
        return (new Geocoder(new Fab { H = f }, cfg), f);
    }

    [Fact]
    public async Task Acha_o_endereco_para_no_endereco()
    {
        var (g, f) = Novo(_ => true);
        var r = await g.BuscarHierarquicoAsync("Brasil", "SP", "Campinas", "Av. X, 10");
        Assert.True(r.Ok); Assert.Equal("endereco", r.Nivel); Assert.Equal(new[] { "endereco" }, f.Chamadas);
    }

    [Fact]
    public async Task Sem_endereco_para_na_cidade_sem_cidade_para_no_estado_sem_estado_para_no_pais()
    {
        var (g, f) = Novo(q => !q.ContainsKey("street") && !q.ContainsKey("q"));
        var r = await g.BuscarHierarquicoAsync("Brasil", "SP", "Campinas", "Rua inexistente");
        Assert.Equal("cidade", r.Nivel); Assert.Equal(new[] { "endereco", "livre", "cidade" }, f.Chamadas); Assert.Contains("não encontrado: endereco", r.Mensagem);

        (g, f) = Novo(q => !q.ContainsKey("street") && !q.ContainsKey("q") && !q.ContainsKey("city"));
        r = await g.BuscarHierarquicoAsync("Brasil", "SP", "Cidadeinexistente", "Rua");
        Assert.Equal("estado", r.Nivel); Assert.Equal(new[] { "endereco", "livre", "cidade", "estado" }, f.Chamadas);

        (g, f) = Novo(q => q.Keys.All(k => k is "country" or "format" or "limit" or "accept-language" or "email"));
        r = await g.BuscarHierarquicoAsync("Brasil", "Estadoinexistente", "Cidade", "Rua");
        Assert.Equal("pais", r.Nivel); Assert.Equal(new[] { "endereco", "livre", "cidade", "estado", "pais" }, f.Chamadas);

        (g, f) = Novo(_ => false);
        r = await g.BuscarHierarquicoAsync("Xyz", "", "", "");
        Assert.False(r.Ok); Assert.Equal(new[] { "pais" }, f.Chamadas);
    }

    [Fact]
    public async Task Niveis_sem_dado_sao_pulados_e_sem_configuracao_nao_simula()
    {
        var (g, f) = Novo(_ => true);
        var r = await g.BuscarHierarquicoAsync("Chile", "Antofagasta", "", "Rua sem cidade");   // sem cidade: não usa a busca por campos, mas tenta o texto livre
        Assert.Equal("endereco", r.Nivel); Assert.Equal(new[] { "livre" }, f.Chamadas);
        (g, f) = Novo(q => !q.ContainsKey("q"));
        r = await g.BuscarHierarquicoAsync("Chile", "Antofagasta", "", "Rua sem cidade");
        Assert.Equal("estado", r.Nivel); Assert.Equal(new[] { "livre", "estado" }, f.Chamadas);
        var (g2, f2) = Novo(_ => true, contato: "", ativo: "false");
        var r2 = await g2.BuscarHierarquicoAsync("Brasil", "SP", "Campinas", "");
        Assert.False(r2.Ok); Assert.Empty(f2.Chamadas); Assert.Contains("desativada", r2.Mensagem);
        var (g3, f3) = Novo(_ => true, contato: "");                                   // sem e-mail: funciona (contato é opcional)
        Assert.True((await g3.BuscarHierarquicoAsync("Brasil", "SP", "Campinas", "")).Ok);
    }

    [Fact]
    public async Task Endereco_inteiro_num_campo_so_acha_rua_ou_cep_e_nao_cai_no_pais()
    {
        // ficha do técnico com tudo no campo de endereço e cidade/estado vazios
        var (g, f) = Novo(q => q.ContainsKey("q"));
        var r = await g.BuscarHierarquicoAsync("Brasil", "", "", "Rua das Flores, 120 - Centro, Sorocaba - SP, 18010-000");
        Assert.Equal("endereco", r.Nivel); Assert.Equal(new[] { "endereco", "endereco", "livre" }, f.Chamadas);   // rua+número, rua, texto livre
        (g, f) = Novo(q => q.ContainsKey("postalcode"));
        r = await g.BuscarHierarquicoAsync("Brasil", "", "", "Rua das Flores, 120 - Centro, Sorocaba - SP, 18010-000");
        Assert.Equal("cep", r.Nivel); Assert.Equal(new[] { "endereco", "endereco", "livre", "cep" }, f.Chamadas);
        (g, f) = Novo(q => q.ContainsKey("city") && !q.ContainsKey("street"));
        r = await g.BuscarHierarquicoAsync("Brasil", "", "", "Rua das Flores, 120 - Centro, Sorocaba - SP");
        Assert.Equal("cidade", r.Nivel);                 // pior caso: cidade tirada do texto, nunca só o país
    }

    [Fact]
    public async Task Sigla_de_estado_brasileiro_e_expandida_e_pais_em_ingles_funciona()
    {
        string? estadoVisto = null;
        var (g, f) = Novo(q => { q.TryGetValue("state", out estadoVisto); return true; });
        var r = await g.BuscarHierarquicoAsync("Brazil", "MG", "Itaú de Minas", "Rodovia MG 050 Km 341 - Taboca");
        Assert.True(r.Ok); Assert.Equal("Minas Gerais", estadoVisto);
        var (g2, _) = Novo(q => { q.TryGetValue("state", out estadoVisto); return true; });
        await g2.BuscarHierarquicoAsync("Chile", "MG", "X", "");
        Assert.Equal("MG", estadoVisto);                     // fora do Brasil a sigla não é alterada
    }

    [Fact]
    public async Task Planta_e_localizada_em_cascata_e_marca_o_nivel()
    {
        using var a = new Amb(); var (g, _) = Novo(q => !q.ContainsKey("street") && !q.ContainsKey("q"));
        var p = await a.Svc.SalvarPlantaAsync(a.Admin, new Planta { Nome = "P", Pais = "Brasil", Estado = "SP", Cidade = "Campinas", Rua = "Rua que não existe" }, g);
        Assert.True(p.TemCoord); Assert.Equal("ok", p.GeoStatus); Assert.Equal("cidade", p.GeoNivel); Assert.Contains("aproximada ao nível de cidade", p.GeoFonte);
        a.Svc.CorrigirPosicao(a.Admin, p.Id, -10, -40);
        Assert.Equal("manual", a.Db.Plantas.Obter(p.Id)!.GeoStatus); Assert.Equal("", a.Db.Plantas.Obter(p.Id)!.GeoNivel);
    }
}

public class EnderecoBrasileiroTests
{
    [Theory]
    [InlineData("Rua paraiba, 244 Jardim tarumã", "Rua paraiba", "244", "Jardim tarumã")]
    [InlineData("Rua Paraíba 244 Jardim Tarumã", "Rua Paraíba", "244", "Jardim Tarumã")]
    [InlineData("Rua das Flores, 120 - Centro", "Rua das Flores", "120", "Centro")]
    [InlineData("Av. Brasil, nº 1000, apto 12, Vila Nova", "Av. Brasil", "1000", "Vila Nova")]
    [InlineData("Avenida 9 de Julho 500", "Avenida 9 de Julho", "500", "")]
    [InlineData("Rua 7, 120", "Rua 7", "120", "")]
    [InlineData("Rua 7", "Rua 7", "", "")]
    [InlineData("Rodovia MG 050 Km 341 - Taboca", "Rodovia MG 050 Km 341", "", "Taboca")]
    [InlineData("Rua X, s/n, Bairro: Industrial", "Rua X", "", "Industrial")]
    public void Separa_logradouro_numero_e_bairro(string entrada, string logradouro, string numero, string bairro)
    {
        Assert.Equal((logradouro, numero, bairro), Geocoder.Logradouro(entrada));
    }

    [Theory]
    [InlineData("Rua Paraíba", "Rua paraiba", true)]
    [InlineData("Avenida Doutor João Silva", "Av. Dr. João Silva", true)]
    [InlineData("Rua Paraíba Nova", "Rua Paraiba", false)]
    [InlineData("Rua Pernambuco", "Rua Paraiba", false)]
    public void Confere_o_nome_da_rua(string encontrada, string digitada, bool igual) => Assert.Equal(igual, Geocoder.MesmaRua(encontrada, digitada));

    /// <summary>Simula Nominatim (/search) e Photon (/api/) ao mesmo tempo.</summary>
    private sealed class Servicos2 : HttpMessageHandler
    {
        public List<string> Chamadas = new();
        public Func<Dictionary<string, string>, string> Nominatim = _ => "[]";
        public Func<string, string> Photon = _ => "{\"features\":[]}";
        public int StatusNominatim = 200;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var pq = System.Web.HttpUtility.ParseQueryString(req.RequestUri!.Query);
            var q = pq.AllKeys.Where(k => k is not null).ToDictionary(k => k!, k => pq[k]!);
            if (req.RequestUri.AbsolutePath.StartsWith("/api"))
            {
                Chamadas.Add("photon:" + q["q"]);
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(Photon(q["q"])) });
            }
            Chamadas.Add(q.ContainsKey("street") ? "rua:" + q["street"] : q.ContainsKey("q") ? "livre:" + q["q"] : q.ContainsKey("city") ? "cidade" : "outro");
            if (StatusNominatim != 200) return Task.FromResult(new HttpResponseMessage((System.Net.HttpStatusCode)StatusNominatim));
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(Nominatim(q)) });
        }
    }
    private sealed class Fab : IHttpClientFactory { public HttpMessageHandler H = null!; public HttpClient CreateClient(string n) => new(H); }
    private static Geocoder Geo(Servicos2 h) => new(new Fab { H = h },
        new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Geocoding:IntervaloMs"] = "0" }).Build());
    private static string Feat(string tipo, string nome, string cidade, string estado, double lat = -23.18, double lon = -46.88, string rua = "") =>
        "{\"type\":\"Feature\",\"geometry\":{\"type\":\"Point\",\"coordinates\":[" + lon.ToString(System.Globalization.CultureInfo.InvariantCulture) + "," + lat.ToString(System.Globalization.CultureInfo.InvariantCulture) +
        "]},\"properties\":{\"type\":\"" + tipo + "\",\"name\":\"" + nome + "\",\"street\":\"" + rua + "\",\"city\":\"" + cidade + "\",\"state\":\"" + estado + "\",\"countrycode\":\"BR\"}}";
    private const string CidadeJundiai = "[{\"lat\":\"-23.18\",\"lon\":\"-46.89\",\"display_name\":\"Jundiaí\",\"place_rank\":16,\"addresstype\":\"city\"}]";

    [Fact]
    public async Task Bairro_grudado_no_numero_nao_atrapalha_a_busca_da_rua()
    {
        // o caso da ficha: "Rua paraiba, 244 Jardim tarumã" — o mapa tem a rua, mas não o número
        var h = new Servicos2 { Nominatim = q => q.TryGetValue("street", out var st) && st == "Rua paraiba"
            ? "[{\"lat\":\"-23.1801\",\"lon\":\"-46.8702\",\"display_name\":\"Rua Paraíba, Jardim Tarumã, Jundiaí\",\"place_rank\":26,\"addresstype\":\"road\"}]" : "[]" };
        var r = await Geo(h).BuscarHierarquicoAsync("Brasil", "São Paulo", "Jundiaí", "Rua paraiba, 244 Jardim tarumã");
        Assert.True(r.Ok); Assert.Equal("endereco", r.Nivel); Assert.Equal(-23.1801, r.Lat);
        Assert.Equal(new[] { "rua:244 Rua paraiba", "rua:Rua paraiba" }, h.Chamadas);
    }

    [Fact]
    public async Task Photon_entra_quando_o_nominatim_nao_acha_e_so_vale_a_mesma_rua_e_cidade()
    {
        var h = new Servicos2 { Nominatim = q => q.ContainsKey("city") && !q.ContainsKey("street") ? CidadeJundiai : "[]",
            Photon = _ => "{\"features\":[" + Feat("street", "Rua Paraíba", "Campinas", "São Paulo", -22.9) + "," + Feat("street", "Rua Pernambuco", "Jundiaí", "São Paulo", -23.2) + "," + Feat("house", "", "Jundiaí", "São Paulo", -23.1805, rua: "Rua Paraíba") + "]}" };
        var r = await Geo(h).BuscarHierarquicoAsync("Brasil", "SP", "Jundiaí", "Rua paraiba, 244 Jardim tarumã");
        Assert.True(r.Ok); Assert.Equal("endereco", r.Nivel); Assert.Equal(-23.1805, r.Lat);       // ignorou outra cidade e outra rua
        Assert.Equal("OpenStreetMap/Photon", r.Fonte);

        // nenhum candidato confere: não inventa, desce para o bairro/cidade
        h = new Servicos2 { Nominatim = q => q.ContainsKey("city") && !q.ContainsKey("street") ? CidadeJundiai : "[]",
            Photon = _ => "{\"features\":[" + Feat("street", "Rua Paraíba", "Campinas", "São Paulo") + "]}" };
        r = await Geo(h).BuscarHierarquicoAsync("Brasil", "SP", "Jundiaí", "Rua paraiba, 244 Jardim tarumã");
        Assert.Equal("cidade", r.Nivel);
        Assert.Contains(h.Chamadas, c => c == "livre:Jardim tarumã, Jundiaí, São Paulo, Brasil");    // tentou o bairro antes da cidade
    }

    [Fact]
    public async Task Nominatim_fora_do_ar_continua_pelo_photon_e_avisa_quando_nada_responde()
    {
        var h = new Servicos2 { StatusNominatim = 403, Photon = q => q.StartsWith("Rua") ? "{\"features\":[" + Feat("street", "Rua Paraíba", "Jundiaí", "São Paulo", -23.1801) + "]}" : "{\"features\":[]}" };
        var r = await Geo(h).BuscarHierarquicoAsync("Brasil", "SP", "Jundiaí", "Rua paraiba, 244");
        Assert.True(r.Ok); Assert.Equal(-23.1801, r.Lat);
        Assert.Single(h.Chamadas, c => c.StartsWith("rua:"));                                 // não insiste no serviço que recusou

        var fora = new Servicos2 { StatusNominatim = 503, Photon = _ => throw new HttpRequestException("sem rede") };
        r = await Geo(fora).BuscarHierarquicoAsync("Brasil", "SP", "Jundiaí", "Rua paraiba, 244");
        Assert.False(r.Ok); Assert.True(r.ErroServico); Assert.Contains("Não foi possível acessar o serviço de mapas", r.Mensagem);
    }

    [Fact]
    public async Task Localizar_a_casa_guarda_o_que_foi_encontrado()
    {
        using var a = new Amb(); var t = a.NovoTec();
        var tt = a.Db.Tecnicos.Obter(t.Id)!; tt.Endereco = "Rua paraiba, 244 Jardim tarumã"; tt.Cidade = "Jundiaí"; tt.Estado = "SP"; tt.Pais = "Brasil"; a.Db.Tecnicos.Salvar(tt);
        var h = new Servicos2 { Nominatim = q => q.TryGetValue("street", out var st) && st == "Rua paraiba"
            ? "[{\"lat\":\"-23.1801\",\"lon\":\"-46.8702\",\"display_name\":\"Rua Paraíba, Jardim Tarumã, Jundiaí\",\"place_rank\":26,\"addresstype\":\"road\"}]" : "[]" };
        var r = await a.Svc.LocalizarCasaAsync(a.Admin, t.Id, Geo(h));
        Assert.True(r.Ok);
        var salvo = a.Db.Tecnicos.Obter(t.Id)!;
        Assert.Equal(-23.1801, salvo.CasaLat); Assert.Equal("endereco", salvo.CasaGeoNivel); Assert.Contains("Jardim Tarumã", salvo.CasaGeoFonte);
    }
}

public class LocalizacaoAutomaticaTests
{
    private sealed class Mapa : HttpMessageHandler
    {
        public List<string> Cidades = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var pq = System.Web.HttpUtility.ParseQueryString(req.RequestUri!.Query);
            var corpo = "[]";
            if (!req.RequestUri.AbsolutePath.StartsWith("/api") && pq["city"] is { } c && pq["street"] is null)
            {
                Cidades.Add(c);
                corpo = "[{\"lat\":\"-23.18\",\"lon\":\"-46.89\",\"display_name\":\"" + c + "\",\"place_rank\":16,\"addresstype\":\"city\"}]";
            }
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(corpo) });
        }
    }
    private sealed class Fab : IHttpClientFactory { public HttpMessageHandler H = null!; public HttpClient CreateClient(string n) => new(H); }
    private static IConfiguration Cfg() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Geocoding:IntervaloMs"] = "0", ["Geocoding:PhotonUrl"] = "" }).Build();

    private static async Task Esperar(GeocodificacaoJob job) { for (var i = 0; i < 200 && job.Rodando; i++) await Task.Delay(50); Assert.False(job.Rodando); }

    [Fact]
    public void So_entram_as_nao_consultadas_versao_antiga_ou_ha_mais_de_30_dias()
    {
        var agora = DateTime.UtcNow; var versao = agora.AddDays(-1);
        Planta P(DateTime? t, bool coord = false, string nivel = "cidade", string status = "ok") =>
            new() { Nome = "P", Cidade = "X", GeoTentativaEm = t, Lat = coord ? -1 : null, Lon = coord ? -1 : null, GeoNivel = nivel, GeoStatus = coord ? status : "pendente" };
        Assert.True(GeocodificacaoJob.ElegivelAutomatico(P(null), agora, versao));                    // importada, nunca consultada
        Assert.False(GeocodificacaoJob.ElegivelAutomatico(P(agora.AddHours(-2)), agora, versao));      // já tentada com a busca atual
        Assert.True(GeocodificacaoJob.ElegivelAutomatico(P(agora.AddDays(-3)), agora, versao));        // tentada com a versão antiga
        Assert.True(GeocodificacaoJob.ElegivelAutomatico(P(agora.AddDays(-40)), agora, null));         // não achada há mais de 30 dias
        Assert.True(GeocodificacaoJob.ElegivelAutomatico(P(agora.AddDays(-3), coord: true), agora, versao));          // aproximada de versão antiga: reconfere
        Assert.False(GeocodificacaoJob.ElegivelAutomatico(P(agora.AddDays(-3), coord: true, nivel: "endereco"), agora, versao));
        Assert.False(GeocodificacaoJob.ElegivelAutomatico(P(null, coord: true, status: "manual"), agora, versao));   // marcada à mão: nunca
        Assert.False(GeocodificacaoJob.ElegivelAutomatico(new Planta { Nome = "Sem local", Pais = "" }, agora, versao));
    }

    [Fact]
    public async Task Localiza_sozinha_as_pendentes_primeiro_as_usadas_em_viagens_e_nao_repete()
    {
        using var a = new Amb(); var t = a.NovoTec();
        var c = a.Svc.SalvarCliente(a.Admin, new Cliente { Nome = "Cli" });
        // importadas: pendentes e nunca consultadas
        var pa = a.Db.Plantas.Salvar(new Planta { ClienteId = c.Id, Nome = "A", Pais = "Brasil", Estado = "SP", Cidade = "Americana", GeoStatus = "pendente" });
        var pz = a.Db.Plantas.Salvar(new Planta { ClienteId = c.Id, Nome = "Z", Pais = "Brasil", Estado = "SP", Cidade = "Zacarias", GeoStatus = "pendente" });
        a.Db.Viagens.Salvar(new Viagem { PlantaId = pz.Id, TecnicoIds = t.Id, Status = Vocab.ViagemPlanejada });
        var h = new Mapa(); var geo = new Geocoder(new Fab { H = h }, Cfg());
        var job = new GeocodificacaoJob(a.Db, a.Svc, geo);
        var auto = new LocalizacaoAutomaticaService(job, geo, a.Db, Cfg(), Microsoft.Extensions.Logging.Abstractions.NullLogger<LocalizacaoAutomaticaService>.Instance);
        Assert.Equal(2, job.FaltamAutomatico());
        Assert.True(auto.Rodada(DateTime.UtcNow)); await Esperar(job);
        Assert.Equal(new[] { "Zacarias", "Americana" }, h.Cidades);                                  // a da viagem primeiro
        Assert.True(a.Db.Plantas.Obter(pa.Id)!.TemCoord); Assert.True(a.Db.Plantas.Obter(pz.Id)!.TemCoord);
        Assert.Equal(0, job.FaltamAutomatico());
        Assert.False(auto.Rodada(DateTime.UtcNow));                                                   // nada mais a fazer: não consulta de novo
    }

    [Fact]
    public async Task Com_outro_computador_trabalhando_ou_parada_pelo_usuario_espera()
    {
        using var a = new Amb(); var c = a.Svc.SalvarCliente(a.Admin, new Cliente { Nome = "Cli" });
        a.Db.Plantas.Salvar(new Planta { ClienteId = c.Id, Nome = "A", Pais = "Brasil", Estado = "SP", Cidade = "Americana", GeoStatus = "pendente" });
        var geo = new Geocoder(new Fab { H = new Mapa() }, Cfg()); var job = new GeocodificacaoJob(a.Db, a.Svc, geo);
        var auto = new LocalizacaoAutomaticaService(job, geo, a.Db, Cfg(), Microsoft.Extensions.Logging.Abstractions.NullLogger<LocalizacaoAutomaticaService>.Instance);
        a.Db.SetCfg("geo_auto_reserva", $"OUTRO-PC|{DateTime.UtcNow.AddMinutes(10):o}");
        Assert.False(auto.Rodada(DateTime.UtcNow));
        Assert.True(auto.Rodada(DateTime.UtcNow.AddMinutes(30)));                                    // a reserva do outro venceu
        job.Parar(); await Esperar(job);
        Assert.False(auto.Rodada(DateTime.UtcNow.AddMinutes(31)));                                   // quem clicou em Parar é respeitado
    }

    [Fact]
    public async Task Rodada_longa_nao_desfaz_edicao_feita_no_meio_do_caminho()
    {
        using var a = new Amb(); var c = a.Svc.SalvarCliente(a.Admin, new Cliente { Nome = "Cli" });
        var p = a.Db.Plantas.Salvar(new Planta { ClienteId = c.Id, Nome = "A", Pais = "Brasil", Estado = "SP", Cidade = "Americana", GeoStatus = "pendente" });
        var bloqueio = new SemaphoreSlim(0);
        var h = new Bloqueia { Liberar = bloqueio };
        var geo = new Geocoder(new Fab { H = h }, Cfg()); var job = new GeocodificacaoJob(a.Db, a.Svc, geo);
        Assert.True(job.IniciarAutomatico());
        await h.Chegou.WaitAsync(TimeSpan.FromSeconds(5));
        var ed = a.Db.Plantas.Obter(p.Id)!; ed.ContatoLocal = "João (portaria)"; a.Db.Plantas.Salvar(ed);   // alguém edita enquanto a rodada consulta
        bloqueio.Release(100); await Esperar(job);
        var fim = a.Db.Plantas.Obter(p.Id)!;
        Assert.True(fim.TemCoord); Assert.Equal("João (portaria)", fim.ContatoLocal);
    }
    private sealed class Bloqueia : HttpMessageHandler
    {
        public SemaphoreSlim Liberar = null!; public SemaphoreSlim Chegou = new(0);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Chegou.Release(); await Liberar.WaitAsync(ct);
            var pq = System.Web.HttpUtility.ParseQueryString(req.RequestUri!.Query);
            var corpo = pq["city"] is { } c && pq["street"] is null ? "[{\"lat\":\"-22.7\",\"lon\":\"-47.3\",\"display_name\":\"" + c + "\",\"place_rank\":16,\"addresstype\":\"city\"}]" : "[]";
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(corpo) };
        }
    }
}

public class PresencaTests
{
    [Fact]
    public void Fecha_quando_o_sistema_e_fechado_no_navegador_mas_nao_ao_recarregar()
    {
        Presenca.Reiniciar(); var t0 = DateTime.UtcNow;
        Presenca.Vivo(); Thread.Sleep(20); Presenca.Saindo();                                   // fechou a aba
        Assert.Null(Presenca.MotivoParaEncerrar(DateTime.UtcNow.AddSeconds(5), t0));            // espera um pouco (pode ser recarregar)
        Assert.Equal("o navegador foi fechado", Presenca.MotivoParaEncerrar(DateTime.UtcNow.AddSeconds(13), t0));
        Presenca.Saindo(); Thread.Sleep(20); Presenca.Vivo();                                   // recarregou: a página nova deu sinal
        Assert.Null(Presenca.MotivoParaEncerrar(DateTime.UtcNow.AddSeconds(30), t0));
        Presenca.Conectou(); Presenca.Saindo();                                                 // outra aba interativa continua aberta
        Assert.Null(Presenca.MotivoParaEncerrar(DateTime.UtcNow.AddHours(5), t0));
        Presenca.Desconectou();                                                                 // a última também fechou
        Assert.Equal("o navegador foi fechado", Presenca.MotivoParaEncerrar(DateTime.UtcNow.AddSeconds(13), t0));
        Presenca.Reiniciar(); Presenca.Vivo();                                                  // navegador encerrado à força: sem aviso de saída
        Assert.Null(Presenca.MotivoParaEncerrar(DateTime.UtcNow.AddMinutes(5), t0));
        Assert.Equal("nenhuma janela do sistema aberta há 10 minutos", Presenca.MotivoParaEncerrar(DateTime.UtcNow.AddMinutes(11), t0));
        Presenca.Reiniciar();
        Assert.Null(Presenca.MotivoParaEncerrar(DateTime.UtcNow.AddMinutes(2), DateTime.UtcNow));
        Assert.Equal("nenhuma janela abriu o sistema", Presenca.MotivoParaEncerrar(DateTime.UtcNow.AddMinutes(4), DateTime.UtcNow));
        Presenca.Reiniciar();
    }
}

public class AjustesCadastroTests
{
    [Fact]
    public void Engenharia_terceiros_e_fabrica_so_entram_na_visao_em_viagem_ou_atendimento()
    {
        Assert.True(Vocab.NaVisao("campo", Vocab.OpDisponivel)); Assert.True(Vocab.NaVisao("", Vocab.OpSemProg));
        foreach (var p in new[] { "esporadico", "engenharia", "terceiro", "fabrica" })
        {
            Assert.False(Vocab.NaVisao(p, Vocab.OpDisponivel)); Assert.False(Vocab.NaVisao(p, Vocab.OpSemProg));
            Assert.True(Vocab.NaVisao(p, Vocab.OpViagem)); Assert.True(Vocab.NaVisao(p, Vocab.OpAtendimento));
        }
        using var a = new Amb();
        var t = a.Svc.SalvarTecnico(a.Admin, new Tecnico { Nome = "Eng", Cidade = "Campinas", Estado = "SP", Perfil = "engenharia" });
        a.Svc.SalvarTecnico(a.Admin, t);                                                   // continua engenharia ao salvar de novo
        Assert.Equal("engenharia", a.Db.Tecnicos.Obter(t.Id)!.Perfil);
        var s = a.Svc.Foto(); var est = AgendaEngine.EstadoEm(s, AgendaEngine.Eventos(s), s.Tecnicos[t.Id], DateTime.UtcNow, DateTime.UtcNow);
        Assert.False(Vocab.NaVisao(t.Perfil, est.Status));                                 // sem viagem: não aparece como disponível
    }

    [Fact]
    public void Excluir_servico_tira_dos_tecnicos_e_so_desativa_se_ja_foi_usado()
    {
        using var a = new Amb();
        var s1 = a.Svc.SalvarServico(a.Admin, new Servico { Nome = "Serviço errado" });
        var s2 = a.Svc.SalvarServico(a.Admin, new Servico { Nome = "Serviço usado" });
        var t = a.Svc.SalvarTecnico(a.Admin, new Tecnico { Nome = "T", Cidade = "X", ServicoIds = $"{s1.Id},{s2.Id}" });
        a.Db.Viagens.Salvar(new Viagem { ServicoId = s2.Id, TecnicoIds = t.Id });
        Assert.True(a.Svc.ExcluirServico(a.Admin, s1.Id));
        Assert.Null(a.Db.Servicos.Obter(s1.Id));
        Assert.False(a.Svc.ExcluirServico(a.Admin, s2.Id));
        Assert.False(a.Db.Servicos.Obter(s2.Id)!.Ativo);                                  // histórico ainda mostra o nome
        Assert.Equal("", a.Db.Tecnicos.Obter(t.Id)!.ServicoIds);
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.ExcluirServico(a.Contr, s2.Id));
    }

    [Fact]
    public void Excluir_usuario_protege_o_proprio_e_o_ultimo_administrador()
    {
        using var a = new Amb();
        a.Svc.SalvarUsuario(a.Admin, new Usuario { Id = "admin", Nome = "Admin", Papel = Roles.Admin, Ativo = true }, "senha-forte-1");
        a.Svc.SalvarUsuario(a.Admin, new Usuario { Id = "rayssa", Nome = "Rayssa", Papel = Roles.Controladoria, Ativo = true }, "senha-forte-1");
        Assert.Throws<ValidacaoException>(() => a.Svc.ExcluirUsuario(a.Admin, "admin"));     // o próprio
        a.Svc.ExcluirUsuario(a.Admin, "rayssa");
        Assert.Null(a.Db.Usuarios.Obter("rayssa"));
        var outro = new Ator { Login = "outro", Nome = "Outro", Papel = Roles.Admin };
        Assert.Throws<ValidacaoException>(() => a.Svc.ExcluirUsuario(outro, "admin"));       // último administrador ativo
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.ExcluirUsuario(a.Gestao, "admin"));
    }
}

/// <summary>Testes que dependem de estado global (Vocab.TiposIndExtras é recarregado a cada Foto()): rodam sozinhos, sem outros testes em paralelo.</summary>
[CollectionDefinition("EstadoGlobal", DisableParallelization = true)]
public class EstadoGlobalCollection { }

[Collection("EstadoGlobal")]
public class TiposCompromissoTests
{
    [Fact]
    public void Cria_tipo_de_compromisso_usa_na_agenda_e_so_exclui_sem_uso()
    {
        using var a = new Amb(); var t = a.NovoTec();
        var k = a.Svc.CriarTipoCompromisso(a.Contr, "Treinamento");
        Assert.Throws<ValidacaoException>(() => a.Svc.CriarTipoCompromisso(a.Contr, "treinamento"));      // repetido
        Assert.Throws<ValidacaoException>(() => a.Svc.CriarTipoCompromisso(a.Contr, "Férias"));
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.CriarTipoCompromisso(a.Consulta, "Reunião"));
        var i = a.Svc.SalvarIndisponibilidade(a.Contr, new Indisponibilidade { TecnicoId = t.Id, Tipo = k, Ini = Amb.Fut(3), Fim = Amb.Fut(3, 17), Motivo = "NR-10" });
        var s = a.Svc.Foto(); var ev = AgendaEngine.Eventos(s).Single(e => e.FonteId == i.Id);
        Assert.Equal("Treinamento — NR-10", ev.Titulo); Assert.Equal(Vocab.EvBloqueio, ev.Tipo);          // ocupa o técnico como bloqueio
        Assert.Throws<ValidacaoException>(() => a.Svc.ExcluirTipoCompromisso(a.Contr, k));               // em uso
        a.Db.Indisponibilidades.Apagar(i.Id);
        a.Svc.ExcluirTipoCompromisso(a.Contr, k);
        Assert.DoesNotContain(Vocab.LerTiposExtras(a.Db.Cfg(Vocab.CfgTiposCompromisso)), x => x.Key == k);
        Assert.Throws<ValidacaoException>(() => a.Svc.SalvarIndisponibilidade(a.Contr, new Indisponibilidade { TecnicoId = t.Id, Tipo = "c_inexistente", Ini = Amb.Fut(3), Fim = Amb.Fut(3, 17) }));
    }
}

public class FeriadosTests
{
    [Fact]
    public void Feriados_nacionais_incluem_os_moveis_e_os_cadastrados_pela_equipe()
    {
        Assert.Equal(new DateTime(2026, 4, 5), Feriados.Pascoa(2026)); Assert.Equal(new DateTime(2025, 4, 20), Feriados.Pascoa(2025));
        var f26 = Feriados.DoAno("", 2026).ToDictionary(f => f.Dia, f => f.Nome);
        Assert.StartsWith("Carnaval", f26[new DateTime(2026, 2, 16)]); Assert.StartsWith("Carnaval", f26[new DateTime(2026, 2, 17)]);
        Assert.Equal("Sexta-feira Santa", f26[new DateTime(2026, 4, 3)]); Assert.StartsWith("Corpus Christi", f26[new DateTime(2026, 6, 4)]);
        Assert.Equal("Finados", f26[new DateTime(2026, 11, 2)]); Assert.Contains("Consciência Negra", f26[new DateTime(2026, 11, 20)]);

        using var a = new Amb();
        a.Svc.AdicionarFeriado(a.Contr, new DateTime(2026, 7, 9), "Revolução Constitucionalista (SP)", anual: true);
        a.Svc.AdicionarFeriado(a.Contr, new DateTime(2026, 12, 14), "Aniversário de Jundiaí", anual: false);
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.AdicionarFeriado(a.Consulta, new DateTime(2026, 1, 25), "Aniversário de SP", true));
        var cfg = a.Svc.Foto().FeriadosCfg;
        Assert.Contains(Feriados.DoAno(cfg, 2027), f => f.Dia == new DateTime(2027, 7, 9));            // todo ano
        Assert.DoesNotContain(Feriados.DoAno(cfg, 2027), f => f.Nome == "Aniversário de Jundiaí");       // só em 2026
        var periodo = Feriados.DoPeriodo(cfg, new DateTime(2026, 12, 1), new DateTime(2026, 12, 31));
        Assert.Equal(new[] { new DateTime(2026, 12, 14), new DateTime(2026, 12, 25) }, periodo.Keys.OrderBy(d => d).ToArray());
        a.Svc.ExcluirFeriado(a.Contr, "2026-12-14", "Aniversário de Jundiaí");
        Assert.DoesNotContain(Feriados.DoAno(a.Svc.Foto().FeriadosCfg, 2026), f => f.Nome == "Aniversário de Jundiaí");
    }
}

public class ContratanteTests
{
    [Fact]
    public void Viagem_guarda_cliente_contratante_opcional_da_mesma_lista_do_cliente_final()
    {
        using var a = new Amb(); var t = a.NovoTec(); var p = a.NovaPlanta("Usina X");
        var contratista = a.NovaPlanta("Contratista Y · Matriz");                                       // mesma lista do cliente final
        var v = a.Svc.SalvarViagem(a.Admin, new Viagem { Projeto = "4500001", PlantaId = p.Id, ContratantePlantaId = contratista.Id, TecnicoIds = t.Id, Status = Vocab.ViagemRascunho }, new(), new());
        var salvo = a.Db.Viagens.Obter(v.Id)!;
        Assert.Equal(contratista.Id, salvo.ContratantePlantaId); Assert.Equal(contratista.ClienteId, salvo.ContratanteId);
        var v2 = a.Svc.SalvarViagem(a.Admin, new Viagem { Projeto = "4500002", PlantaId = p.Id, ContratantePlantaId = p.Id, TecnicoIds = t.Id, Status = Vocab.ViagemRascunho }, new(), new());
        Assert.Equal("", a.Db.Viagens.Obter(v2.Id)!.ContratantePlantaId);                               // igual ao cliente final: não repete
        var v3 = a.Svc.SalvarViagem(a.Admin, new Viagem { Projeto = "4500003", PlantaId = p.Id, TecnicoIds = t.Id, Status = Vocab.ViagemRascunho }, new(), new());
        Assert.Equal("", a.Db.Viagens.Obter(v3.Id)!.ContratantePlantaId);                               // em aberto
        Assert.Throws<ValidacaoException>(() => a.Svc.SalvarViagem(a.Admin, new Viagem { Projeto = "4500004", PlantaId = p.Id, ContratantePlantaId = "nao-existe", TecnicoIds = t.Id, Status = Vocab.ViagemRascunho }, new(), new()));
    }
}

public class VolumeTests
{
    [Fact]
    public void Importa_7000_plantas_em_tempo_razoavel_e_em_um_unico_arquivo()
    {
        using var a = new Amb(); var imp = new Importador(a.Db, a.Svc);
        var sb = new System.Text.StringBuilder("Account;Country;City;State;Address1\n");
        for (var i = 0; i < 7000; i++) sb.Append($"Planta {i:0000};Brasil;Cidade {i % 300};{(i % 2 == 0 ? "SP" : "MG")};Rua {i}, {i % 99}\n");
        var arq = Importador.Ler("grande.csv", new MemoryStream(System.Text.Encoding.UTF8.GetBytes(sb.ToString())));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var linhas = imp.Analisar(arq, Importador.SugerirMapeamento(arq.Cabecalhos));
        var tAnalise = sw.ElapsedMilliseconds;
        var r = imp.Aplicar(a.Admin, linhas); sw.Stop();
        Assert.Equal(7000, r.Importadas); Assert.Empty(r.Rejeitadas);
        Assert.Equal(7000, a.Db.Plantas.Contar());
        Assert.True(a.Db.Store.FileCount("plantas") <= 2, "a importação deve gravar em lote, não um arquivo por planta");
        Assert.True(tAnalise < 5000 && sw.ElapsedMilliseconds < 30000, $"lento: análise {tAnalise} ms, total {sw.ElapsedMilliseconds} ms");
        // reimportar: reconhece tudo pelo nome (índice), sem varrer a lista a cada linha
        sw.Restart(); var l2 = imp.Analisar(arq, Importador.SugerirMapeamento(arq.Cabecalhos));
        Assert.All(l2, x => Assert.True(x.Existente)); Assert.True(sw.ElapsedMilliseconds < 5000, $"reanálise lenta: {sw.ElapsedMilliseconds} ms");
        // leitura de volta (reabrir)
        Assert.Equal(7000, new Db(new ParquetStore(a.Dir)).Plantas.Todos().Count);
    }

    [Fact]
    public void Planilha_xlsx_de_7000_linhas_e_lida()
    {
        using var wb = new ClosedXML.Excel.XLWorkbook(); var ws = wb.AddWorksheet("P");
        string[] cab = { "Account", "Country", "City", "State", "Address1" };
        for (var c = 0; c < 5; c++) ws.Cell(1, c + 1).Value = cab[c];
        for (var i = 0; i < 7000; i++) { ws.Cell(i + 2, 1).Value = "P" + i; ws.Cell(i + 2, 2).Value = "Brasil"; ws.Cell(i + 2, 3).Value = "C" + i % 50; ws.Cell(i + 2, 4).Value = "SP"; ws.Cell(i + 2, 5).Value = "Rua " + i; }
        using var ms = new MemoryStream(); wb.SaveAs(ms); ms.Position = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var arq = Importador.Ler("g.xlsx", ms);
        Assert.Equal(7000, arq.Linhas.Count); Assert.True(sw.ElapsedMilliseconds < 20000, $"leitura xlsx lenta: {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Cache_evita_repetir_consulta_da_mesma_cidade_e_job_grava_em_lotes()
    {
        using var a = new Amb();
        var chamadas = 0;
        var handler = new CountingHandler(() => chamadas++);
        var cfg = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Geocoding:Contato"] = "ti@x.com", ["Geocoding:IntervaloMs"] = "0" }).Build();
        var geo = new Geocoder(new CountingFactory(handler), cfg);
        for (var i = 0; i < 200; i++) a.Db.Plantas.Salvar(new Planta { Nome = "P" + i, Pais = "Brasil", Estado = "SP", Cidade = "Cidade " + i % 5 });   // só cidade: 5 cidades distintas
        var antes = a.Db.Store.FileCount("plantas");
        var job = new GeocodificacaoJob(a.Db, a.Svc, geo);
        Assert.Equal(200, job.Faltam());
        job.Iniciar(a.Admin);
        for (var i = 0; i < 300 && job.Rodando; i++) await Task.Delay(50);
        Assert.False(job.Rodando); Assert.Null(job.Erro);
        Assert.Equal(200, job.Localizadas); Assert.Equal(0, job.Faltam());
        Assert.Equal(205, chamadas);                                        // sem endereço: 1 busca pelo nome de cada planta + 5 cidades (não 200)
        Assert.True(geo.ConsultasEmCache >= 195);
        Assert.True(a.Db.Store.FileCount("plantas") - antes <= 6, "gravação em lotes de 50, não uma por planta");
        Assert.All(a.Db.Plantas.Todos(), p => { Assert.True(p.TemCoord); Assert.Equal("cidade", p.GeoNivel); });
        Assert.Contains(a.Db.Auditorias.Todos(), x => x.Acao == "planta.geocodificar");
    }

    [Fact]
    public async Task Servico_recusando_interrompe_o_job_sem_perder_o_que_ja_foi_feito()
    {
        using var a = new Amb(); var n = 0;
        var handler = new CountingHandler(() => { n++; }, status: () => n > 4 ? System.Net.HttpStatusCode.Forbidden : System.Net.HttpStatusCode.OK);
        var cfg = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Geocoding:Contato"] = "ti@x.com", ["Geocoding:IntervaloMs"] = "0" }).Build();
        for (var i = 0; i < 20; i++) a.Db.Plantas.Salvar(new Planta { Nome = "P" + i, Pais = "Brasil", Estado = "SP", Cidade = "Cidade " + i });
        var job = new GeocodificacaoJob(a.Db, a.Svc, new Geocoder(new CountingFactory(handler), cfg));
        job.Iniciar(a.Admin); for (var i = 0; i < 300 && job.Rodando; i++) await Task.Delay(50);
        Assert.NotNull(job.Erro); Assert.Contains("Interrompido", job.Erro!);
        Assert.Equal(2, job.Localizadas); Assert.Equal(2, a.Db.Plantas.Onde(p => p.TemCoord).Count);      // as 2 primeiras ficaram gravadas
        Assert.True(n <= 8);                                               // (2 consultas por planta: nome e cidade) parou depois de 3 falhas seguidas, sem martelar o serviço
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        private readonly Action _n; private readonly Func<System.Net.HttpStatusCode>? _st;
        public CountingHandler(Action n, Func<System.Net.HttpStatusCode>? status = null) { _n = n; _st = status; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            _n(); var st = _st?.Invoke() ?? System.Net.HttpStatusCode.OK;
            var livre = r.RequestUri!.Query.Contains("&q=");                    // busca pelo nome da planta: não acha
            return Task.FromResult(new HttpResponseMessage(st) { Content = new StringContent(st != System.Net.HttpStatusCode.OK ? "" : livre ? "[]" : "[{\"lat\":\"-23.1\",\"lon\":\"-47.1\",\"display_name\":\"x\",\"place_rank\":16,\"addresstype\":\"city\"}]") });
        }
    }
    private sealed class CountingFactory : IHttpClientFactory { private readonly HttpMessageHandler _h; public CountingFactory(HttpMessageHandler h) => _h = h; public HttpClient CreateClient(string n) => new(_h); }
}

public class BuscaEMarcaTests
{
    private static byte[] Png() => Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    [Fact]
    public void Busca_acha_6000_plantas_por_qualquer_palavra_sem_acento_e_ordena_por_relevancia()
    {
        using var a = new Amb(); var busca = new BuscaPlantas(a.Db);
        var lote = new List<Planta>();
        for (var i = 0; i < 6000; i++) lote.Add(new Planta { Nome = $"Planta {i:0000}", Cidade = i % 3 == 0 ? "São José dos Campos" : "Itaú de Minas", Estado = i % 3 == 0 ? "SP" : "MG", Pais = "Brasil", Rua = "Rodovia " + i });
        lote.Add(new Planta { Nome = "VCimentos Itaú de Minas (Votorantim)", Cidade = "Itaú de Minas", Estado = "MG", Pais = "Brasil", Rua = "Rodovia MG 050 Km 341 - Taboca" });
        a.Db.Plantas.SalvarVarios(lote);
        var sw = System.Diagnostics.Stopwatch.StartNew(); busca.Buscar("x").ToList(); var primeira = sw.ElapsedMilliseconds;   // monta o índice
        sw.Restart();
        var r1 = busca.Buscar("itau minas votorantim").ToList();                  // sem acento, várias palavras, qualquer ordem
        var r2 = busca.Buscar("sao jose campos sp").Take(40).ToList();
        var r3 = busca.Buscar("planta 0042").ToList();
        sw.Stop();
        Assert.Single(r1); Assert.Equal("VCimentos Itaú de Minas (Votorantim)", r1[0].Nome);
        Assert.Equal(40, r2.Count); Assert.All(r2, x => Assert.Equal("SP", x.Estado));
        Assert.Equal("Planta 0042", r3[0].Nome);                                   // nome exato vem primeiro
        Assert.True(sw.ElapsedMilliseconds < 500, $"3 buscas em {sw.ElapsedMilliseconds} ms");
        Assert.True(primeira < 8000, $"índice em {primeira} ms");
        Assert.Equal(6001, busca.Itens().Count);
        // cadastro muda -> índice acompanha
        var nova = a.Db.Plantas.Salvar(new Planta { Nome = "Zeta Nova", Cidade = "Natal", Pais = "Brasil" });
        Assert.Equal(nova.Id, busca.Buscar("zeta natal").Single().Id);
        a.Db.Plantas.Apagar(nova.Id); Assert.Empty(busca.Buscar("zeta natal"));
        // inativas só quando pedido
        var p = a.Db.Plantas.Obter(r1[0].Id)!; p.Ativo = false; a.Db.Plantas.Salvar(p);
        Assert.Empty(busca.Buscar("votorantim")); Assert.Single(busca.Buscar("votorantim", soAtivas: false));
        Assert.Single(busca.Buscar("votorantim", incluirId: p.Id));              // a planta já selecionada continua aparecendo
    }

    [Fact]
    public async Task Logos_validacao_substituicao_e_historico()
    {
        using var a = new Amb();
        var png = await a.Svc.DefinirLogoAsync(a.Admin, "login", "logo.png", new MemoryStream(Png()));
        Assert.Equal("image/png", png.ContentType); Assert.Equal(png.Id, a.Svc.LogoDe("login")!.Id); Assert.Null(a.Svc.LogoDe("menu"));
        var svg = await a.Svc.DefinirLogoAsync(a.Admin, "menu", "l.svg", new MemoryStream(System.Text.Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg' width='10' height='10'><rect width='10' height='10'/></svg>")));
        Assert.Equal("image/svg+xml", svg.ContentType);
        // SVG com script, formato inválido, falso PNG e permissão
        await Assert.ThrowsAsync<ValidacaoException>(() => a.Svc.DefinirLogoAsync(a.Admin, "menu", "x.svg", new MemoryStream(System.Text.Encoding.UTF8.GetBytes("<svg><script>alert(1)</script></svg>"))));
        await Assert.ThrowsAsync<ValidacaoException>(() => a.Svc.DefinirLogoAsync(a.Admin, "menu", "x.svg", new MemoryStream(System.Text.Encoding.UTF8.GetBytes("<svg onload=\"x()\"></svg>"))));
        await Assert.ThrowsAsync<ValidacaoException>(() => a.Svc.DefinirLogoAsync(a.Admin, "menu", "x.gif", new MemoryStream(new byte[] { 1, 2, 3 })));
        await Assert.ThrowsAsync<ValidacaoException>(() => a.Svc.DefinirLogoAsync(a.Admin, "menu", "x.png", new MemoryStream(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 })));
        await Assert.ThrowsAsync<ValidacaoException>(() => a.Svc.DefinirLogoAsync(a.Admin, "menu", "grande.png", new MemoryStream(new byte[4 * 1024 * 1024])));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => a.Svc.DefinirLogoAsync(a.Gestao, "login", "logo.png", new MemoryStream(Png())));
        Assert.Equal(svg.Id, a.Svc.LogoDe("menu")!.Id);                                // recusas não alteram o logo atual
        // troca: o arquivo anterior vai para o histórico e some do cadastro
        var png2 = await a.Svc.DefinirLogoAsync(a.Admin, "login", "novo.png", new MemoryStream(Png()));
        Assert.NotEqual(png.Id, png2.Id); Assert.Null(a.Db.Anexos.Obter(png.Id));
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(a.Dir, "_historico", "arquivos"), "*.bin", SearchOption.AllDirectories));
        Assert.True(a.Svc.PodeAcessar(new Ator(), png2));                              // marca é pública (tela de login)
        // voltar ao padrão e nome
        a.Svc.RemoverLogo(a.Admin, "login"); Assert.Null(a.Svc.LogoDe("login"));
        a.Svc.SalvarNomeSistema(a.Admin, "Acme Técnica", "Campo"); Assert.Equal("Acme Técnica", a.Svc.NomeSistema);
        Assert.Throws<ValidacaoException>(() => a.Svc.SalvarNomeSistema(a.Admin, " ", ""));
        Assert.Contains(a.Db.Auditorias.Todos(), x => x.Acao == "marca.logo");
        // persiste ao reabrir
        Assert.Equal(svg.Id, new Servicos(new Db(new ParquetStore(a.Dir)), a.Arq).LogoDe("menu")!.Id);
    }
}

public class ApresentacaoTests
{
    [Fact]
    public void Padrao_tem_todas_as_etapas_e_normaliza_lixo()
    {
        var c = AutoEtapas.Ler(null);
        Assert.Equal(AutoEtapas.Todas.Length, c.Etapas.Count);
        Assert.Equal("gerencial", c.Etapas[^2]); Assert.Equal("agenda", c.Etapas[^1]);
        var ruim = AutoEtapas.Ler("{\"Etapas\":[\"agenda\",\"xxx\",\"mapa\",\"agenda\"],\"Velocidade\":\"foguete\"}");
        Assert.Equal(new[] { "agenda", "mapa" }, ruim.Etapas); Assert.Equal("normal", ruim.Velocidade);
        Assert.Equal(AutoEtapas.Todas.Length, AutoEtapas.Ler("isto não é json").Etapas.Count);
    }

    [Fact]
    public void Salvar_configuracao_valida_permissao_e_conteudo_e_persiste()
    {
        using var a = new Amb();
        var cfg = new AutoEtapas.Cfg { Etapas = { }, };
        cfg.Etapas = new() { "mapa", "gerencial", "agenda" }; cfg.Graficos = new() { "cartoes" }; cfg.Vistas = new() { "mes" }; cfg.Repetir = false;
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarApresentacao(new Ator { Login = "c", Papel = Roles.Consulta }, cfg));
        a.Svc.SalvarApresentacao(a.Gestao, cfg);
        var lido = a.Svc.ApresentacaoAtual();
        Assert.Equal(new[] { "mapa", "gerencial", "agenda" }, lido.Etapas); Assert.False(lido.Repetir); Assert.Equal(new[] { "mes" }, lido.Vistas);
        Assert.Throws<ValidacaoException>(() => a.Svc.SalvarApresentacao(a.Gestao, new AutoEtapas.Cfg { Etapas = new() }));
        Assert.Throws<ValidacaoException>(() => a.Svc.SalvarApresentacao(a.Gestao, new AutoEtapas.Cfg { Etapas = new() { "agenda" }, Vistas = new() }));
        Assert.Contains(a.Db.Auditorias.Todos(), x => x.Acao == "config.apresentacao");
    }

    [Fact]
    public void Sessao_monta_o_plano_na_ordem_escolhida()
    {
        var s = new Sessao(null!);
        Assert.False(s.IniciarAuto(new AutoEtapas.Cfg { Etapas = new() }));
        Assert.True(s.IniciarAuto(new AutoEtapas.Cfg { Etapas = new() { "agenda", "mapa" }, Velocidade = "lenta" }));
        Assert.Equal("agenda", s.AutoFase); Assert.Equal("lenta", s.AutoVel); Assert.Equal(2, s.AutoPlano.Count);
        s.PararAuto(); Assert.False(s.AutoAtivo);
    }
}

public class PdfAlteracoesTests
{
    [Fact]
    public void Excluir_viagem_de_qualquer_status_remove_tudo_e_audita()
    {
        using var a = new Amb(); var t = a.NovoTec(); var p = a.NovaPlanta();
        var v = a.Svc.SalvarViagem(a.Gestao, new Viagem { Projeto = "4500123", Status = Vocab.ViagemPlanejada, TecnicoIds = t.Id, PlantaId = p.Id }, new(),
            new() { new Atendimento { PlantaId = p.Id, IniPrev = Amb.Fut(3), FimPrev = Amb.Fut(3, 17), TecnicoIds = t.Id } });
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.ExcluirViagem(a.Consulta, v.Id));
        a.Svc.ExcluirViagem(a.Gestao, v.Id);
        Assert.Null(a.Db.Viagens.Obter(v.Id));
        Assert.Empty(a.Db.Atendimentos.Onde(x => x.ViagemId == v.Id));
        Assert.Contains(a.Db.Auditorias.Todos(), x => x.Acao == "viagem.excluir" && x.Resumo.Contains("4500123"));
    }

    [Fact]
    public void Projeto_aparece_no_titulo_dos_eventos_e_atendimento_herda_da_viagem()
    {
        using var a = new Amb(); var t = a.NovoTec(); var p = a.NovaPlanta();
        a.Svc.SalvarViagem(a.Gestao, new Viagem { Projeto = "P-77", Equipamentos = "Ventilador VA-1\nMotor M-2", Status = Vocab.ViagemPlanejada, TecnicoIds = t.Id, PlantaId = p.Id }, new(),
            new() { new Atendimento { PlantaId = p.Id, IniPrev = Amb.Fut(3), FimPrev = Amb.Fut(3, 17), TecnicoIds = t.Id } });
        a.Svc.SalvarAtendimentoAvulso(a.Gestao, new Atendimento { Projeto = "AV-9", Equipamentos = "Compressor", PlantaId = p.Id, TecnicoIds = t.Id, IniPrev = Amb.Fut(9), FimPrev = Amb.Fut(9, 17) });
        var ev = AgendaEngine.Eventos(a.Svc.Foto());
        var daViagem = ev.Single(e => e.Fonte == "atend" && e.ViagemId != "");
        Assert.Equal("P-77", daViagem.Projeto); Assert.StartsWith("Proj. P-77 · ", daViagem.Titulo); Assert.Equal(2, Ui.Linhas(daViagem.Equipamentos).Count);
        Assert.StartsWith("Proj. AV-9 · ", ev.Single(e => e.Fonte == "atend" && e.ViagemId == "").Titulo);
        Assert.Throws<ValidacaoException>(() => Ui.ExigirProjeto("  "));
    }

    [Fact]
    public void Fora_de_viagem_fica_sempre_na_base_da_BU()
    {
        using var a = new Amb(); var t = a.NovoTec(); var c = a.NovoTec();
        t = a.Db.Tecnicos.Obter(t.Id)!; t.CasaLat = -23.5; t.CasaLon = -46.6; t.Cidade = "São Paulo"; t.Estado = "SP"; a.Svc.SalvarTecnico(a.Gestao, t);
        c = a.Db.Tecnicos.Obter(c.Id)!; c.BU = "HCHL"; a.Svc.SalvarTecnico(a.Admin, c);
        a.Svc.SalvarHowdenAsync(a.Admin, "Howden South America", "Rua Teste, 1", "Cidade X", "MG", "Brasil", -19.9, -44.0, null).GetAwaiter().GetResult();
        a.Svc.SalvarHowdenAsync(a.Admin, "Howden Chile", "Av. Teste, 2", "Santiago", "", "Chile", -33.4, -70.6, null, "HCHL").GetAwaiter().GetResult();
        var agora = DateTime.UtcNow;
        var s = a.Svc.Foto(); var ev = AgendaEngine.Eventos(s);
        var est = AgendaEngine.EstadoEm(s, ev, s.Tecnicos[t.Id], agora, agora);
        // a casa do cadastro não vale mais: fica na base da HSA
        Assert.Equal(Vocab.OpDisponivel, est.Status); Assert.Equal("howden", est.LocalFonte); Assert.Equal(-19.9, est.Lat); Assert.Equal("Howden South America", est.LocalTexto);
        var ec = AgendaEngine.EstadoEm(s, ev, s.Tecnicos[c.Id], agora, agora);
        Assert.Equal("howden", ec.LocalFonte); Assert.Equal(-33.4, ec.Lat); Assert.Equal("Howden Chile", ec.LocalTexto);
        Assert.Equal("Howden South America", a.Svc.Howden().nome); Assert.Equal(-33.4, a.Svc.Howden("HCHL").lat);
        Assert.Throws<ValidacaoException>(() => a.Svc.SalvarHowdenAsync(a.Admin, "X Y", "", "", "", "", null, null, null, "ZZZ").GetAwaiter().GetResult());
    }
}

public class ControleViagemTests
{
    private static (Amb a, Viagem v, Tecnico t) Base()
    {
        var a = new Amb(); var t = a.NovoTec(); var p = a.NovaPlanta();
        var tt = a.Db.Tecnicos.Obter(t.Id)!; tt.Nome = "José Braga"; tt.Email = "jose.braga@empresa.com"; a.Svc.SalvarTecnico(a.Gestao, tt);
        var pl = a.Db.Plantas.Obter(p.Id)!; pl.Nome = "Unidade de Fertilizantes III"; pl.Rua = "Rodovia BR-158"; pl.Cidade = "Três Lagoas"; pl.Estado = "MS"; pl.Cep = "79641-300"; a.Db.Plantas.Salvar(pl, "t");
        var v = a.Svc.SalvarViagem(a.Gestao, new Viagem { Projeto = "4500123", Status = Vocab.ViagemPlanejada, TecnicoIds = t.Id, PlantaId = p.Id }, new(),
            new() { new Atendimento { PlantaId = p.Id, IniPrev = Amb.Fut(3, 8), FimPrev = Amb.Fut(6, 17), TecnicoIds = t.Id } });
        return (a, v, tt);
    }

    [Fact]
    public void Viagem_nova_tem_a_lista_padrao_e_marcar_registra_quem_e_quando()
    {
        var (a, v, _) = Base(); using var _a = a;
        var l = Checklist.Ler(a.Db.Viagens.Obter(v.Id)!.Checklist);
        Assert.Equal(17, l.Count); Assert.Equal("Solicitação de Serviço (PJ)", l[0].Texto); Assert.Equal("Cobrança (Rayssa)", l[^1].Texto);
        l = a.Svc.MarcarItem(a.Gestao, v.Id, 0, true);
        Assert.True(l[0].Feito); Assert.NotNull(l[0].Em); Assert.False(string.IsNullOrEmpty(l[0].Por));
        a.Svc.AdicionarItemChecklist(a.Gestao, v.Id, "Crachá do cliente");
        Assert.Throws<ValidacaoException>(() => a.Svc.AdicionarItemChecklist(a.Gestao, v.Id, "crachá do CLIENTE"));
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.MarcarItem(a.Consulta, v.Id, 1, true));
        // salvar a viagem pelo formulário (cópia antiga) não apaga o que foi marcado
        var copia = a.Db.Viagens.Obter(v.Id)!.Copia<Viagem>(); copia.Checklist = "";
        a.Svc.SalvarViagem(a.Gestao, copia, new(), a.Db.Atendimentos.Onde(x => x.ViagemId == v.Id));
        var final = Checklist.Ler(a.Db.Viagens.Obter(v.Id)!.Checklist);
        Assert.Equal(18, final.Count); Assert.True(final[0].Feito);
        Assert.Equal((1, 18), Checklist.Progresso(a.Db.Viagens.Obter(v.Id)!));
    }

    [Fact]
    public void Responsavel_da_equipe_de_controle_e_troca_auditada()
    {
        var (a, v, _) = Base(); using var _a = a;
        a.Svc.SalvarUsuario(a.Admin, new Usuario { Id = "ana", Nome = "Ana", Papel = Roles.Controladoria, EquipeControle = true }, "senha-forte-1");
        a.Svc.SalvarUsuario(a.Admin, new Usuario { Id = "rayssa", Nome = "Rayssa", Papel = Roles.Controladoria, EquipeControle = true }, "senha-forte-1");
        Assert.Throws<ValidacaoException>(() => a.Svc.SalvarUsuario(a.Admin, new Usuario { Id = "xx", Nome = "X", Papel = Roles.Consulta, EquipeControle = true }, "senha-forte-1"));
        Assert.Equal(new[] { "ana", "rayssa" }, a.Svc.EquipeControle().Select(u => u.Id));
        a.Svc.DefinirResponsavel(a.Gestao, v.Id, "ana");
        a.Svc.DefinirResponsavel(a.Gestao, v.Id, "rayssa");
        var vv = a.Db.Viagens.Obter(v.Id)!;
        Assert.Equal("rayssa", vv.ResponsavelLogin); Assert.Equal("Rayssa", vv.Responsavel);
        Assert.Contains(a.Db.Auditorias.Todos(), x => x.Acao == "viagem.responsavel" && x.Resumo.Contains("Ana → Rayssa"));
    }

    [Fact]
    public void Email_da_OS_monta_assunto_saudacao_endereco_datas_e_eml_com_anexo()
    {
        var (a, v, t) = Base(); using var _a = a;
        var pdf = System.Text.Encoding.ASCII.GetBytes("%PDF-1.4 teste");
        a.Svc.AnexarAsync(a.Gestao, "viagem", v.Id, "JOSE BRAGA - Voo.pdf", new MemoryStream(pdf), "voo").GetAwaiter().GetResult();
        Assert.Equal("voo", a.Db.Anexos.Onde(x => x.DonoId == v.Id).Single().Categoria);
        var r = a.Svc.RascunhoOs(a.Gestao, v.Id);
        Assert.Equal("4500123 – VISITA TÉCNICA – UNIDADE DE FERTILIZANTES III", r.Assunto);
        Assert.Equal("jose.braga@empresa.com", r.Para);
        Assert.StartsWith("Braga, ", r.Saudacao);
        Assert.Contains("Rodovia BR-158 – Três Lagoas – MS – CEP: 79641-300", r.Endereco);
        Assert.Matches(@"A viagem será em \d\d/\d\d com retorno previsto para \d\d/\d\d\.", r.Datas);
        Assert.Single(r.AnexoIds);
        Assert.Equal("bom dia", EmailOs.Cumprimento(new DateTime(2026, 10, 13, 9, 0, 0)));
        Assert.Equal("boa tarde", EmailOs.Cumprimento(new DateTime(2026, 10, 13, 14, 0, 0)));
        Assert.Equal("boa noite", EmailOs.Cumprimento(new DateTime(2026, 10, 13, 20, 0, 0)));
        Assert.Equal("Braga e Torso", EmailOs.NomesSaudacao(new[] { "José Braga", "Carlos Torso" }));
        r.Contato = "Jessé Rodrigues"; r.Escopo = "Levantamento em campo."; r.UsaCarro = false;
        var html = EmailOs.Html(r);
        Assert.Contains("ORDEM DE SERVIÇO – VISITA TÉCNICA – UNIDADE DE FERTILIZANTES III", html); Assert.Contains("Levantamento em campo.", html); Assert.DoesNotContain("Carro:", html);
        var eml = System.Text.Encoding.UTF8.GetString(EmailOs.Eml(r, a.Svc.ArquivosDaViagem(a.Gestao, v.Id, r.AnexoIds)));
        Assert.Contains("X-Unsent: 1", eml); Assert.Contains("To: jose.braga@empresa.com", eml); Assert.Contains("Content-Disposition: attachment", eml);
        a.Svc.SalvarTextosOs(a.Gestao, v.Id, r);
        a.Svc.RegistrarOs(a.Gestao, v.Id, r, "gerado (.eml)", marcarChecklist: true);
        var vv = a.Db.Viagens.Obter(v.Id)!;
        Assert.Equal("-", vv.OsCarro); Assert.Equal("Levantamento em campo.", vv.OsEscopo); Assert.NotNull(vv.OsGeradoEm);
        Assert.True(Checklist.Ler(vv.Checklist).Single(i => i.Texto == Checklist.ItemOrdemServico).Feito);
        Assert.False(a.Svc.RascunhoOs(a.Gestao, v.Id).UsaCarro);      // o que foi editado volta no próximo envio
    }
}

public class HistoricoViagemTests
{
    [Fact]
    public void Registros_do_historico_com_autor_e_permissoes()
    {
        using var a = new Amb(); var t = a.NovoTec(); var p = a.NovaPlanta();
        var v = a.Svc.SalvarViagem(a.Gestao, new Viagem { Projeto = "P1", Status = Vocab.ViagemPlanejada, TecnicoIds = t.Id, PlantaId = p.Id }, new(),
            new() { new Atendimento { PlantaId = p.Id, IniPrev = Amb.Fut(3), FimPrev = Amb.Fut(3, 17), TecnicoIds = t.Id } });
        var n = a.Svc.SalvarNota(a.Gestao, new NotaViagem { ViagemId = v.Id, Tipo = "logistica", Texto = "Voo remarcado para 14/10 às 08h." });
        a.Svc.SalvarNota(a.Contr, new NotaViagem { ViagemId = v.Id, Tipo = "cliente", Texto = "Cliente pediu integração presencial.", Quando = DateTime.UtcNow.AddDays(-1) });
        Assert.Throws<ValidacaoException>(() => a.Svc.SalvarNota(a.Gestao, new NotaViagem { ViagemId = v.Id, Texto = " " }));
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarNota(a.Consulta, new NotaViagem { ViagemId = v.Id, Texto = "x y" }));
        var l = a.Svc.NotasDaViagem(a.Gestao, v.Id);
        Assert.Equal(2, l.Count); Assert.Equal("Voo remarcado para 14/10 às 08h.", l[0].Texto); Assert.Equal("g", l[0].AutorNome);     // sem cadastro de usuário: fica o login
        // outra pessoa não altera nem exclui o registro de quem escreveu
        n.Texto = "alterado"; Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarNota(a.Contr, n));
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.ExcluirNota(a.Contr, n.Id));
        a.Svc.SalvarNota(a.Gestao, n); Assert.NotNull(a.Db.NotasViagem.Obter(n.Id)!.EditadoEm);
        a.Svc.ExcluirNota(a.Gestao, n.Id); Assert.Single(a.Svc.NotasDaViagem(a.Gestao, v.Id));
        Assert.Contains(a.Svc.EventosDaViagem(v.Id), x => x.Acao == "viagem.criar");
        Assert.Contains(a.Db.Auditorias.Todos(), x => x.Acao == "viagem.historico");
        a.Svc.ExcluirViagem(a.Gestao, v.Id); Assert.Empty(a.Db.NotasViagem.Onde(x => x.ViagemId == v.Id));
    }
}

public class TecnicoNaViagemTests
{
    private static (Amb a, Viagem v, Ator tec, Ator outroTec) Base()
    {
        var a = new Amb(); var t = a.NovoTec("Técnico Escalado"); var t2 = a.NovoTec("Outro Técnico"); var p = a.NovaPlanta();
        var v = a.Svc.SalvarViagem(a.Gestao, new Viagem { Projeto = "P9", Status = Vocab.ViagemConfirmada, TecnicoIds = t.Id, PlantaId = p.Id }, new(),
            new() { new Atendimento { PlantaId = p.Id, IniPrev = Amb.Fut(3), FimPrev = Amb.Fut(4, 17), TecnicoIds = t.Id } });
        return (a, v, new Ator { Login = "tec1", Nome = "Técnico Escalado", Papel = Roles.Tecnico, TecnicoId = t.Id },
                      new Ator { Login = "tec2", Nome = "Outro Técnico", Papel = Roles.Tecnico, TecnicoId = t2.Id });
    }

    [Fact]
    public void Tecnico_escalado_registra_no_historico_e_mexe_na_lista_de_verificacao()
    {
        var (a, v, tec, outro) = Base(); using var _a = a;
        Assert.True(a.Svc.PodeParticipar(tec, a.Db.Viagens.Obter(v.Id)!));
        Assert.False(a.Svc.PodeParticipar(outro, a.Db.Viagens.Obter(v.Id)!));
        Assert.False(a.Svc.PodeParticipar(a.Consulta, a.Db.Viagens.Obter(v.Id)!));
        // histórico
        var n = a.Svc.SalvarNota(tec, new NotaViagem { ViagemId = v.Id, Tipo = "cliente", Texto = "Cliente liberou a área às 9h." });
        Assert.Equal("tec1", n.Autor);
        n.Texto = "Cliente liberou a área às 10h."; a.Svc.SalvarNota(tec, n);
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarNota(outro, new NotaViagem { ViagemId = v.Id, Texto = "não é minha viagem" }));
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarNota(a.Consulta, new NotaViagem { ViagemId = v.Id, Texto = "consulta não escreve" }));
        var doGestor = a.Svc.SalvarNota(a.Gestao, new NotaViagem { ViagemId = v.Id, Texto = "Hotel confirmado." });
        doGestor.Texto = "mexido"; Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarNota(tec, doGestor));     // registro de outra pessoa
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.ExcluirNota(outro, n.Id));
        a.Svc.ExcluirNota(tec, n.Id);
        Assert.Single(a.Svc.NotasDaViagem(tec, v.Id));
        // lista de verificação
        var l = a.Svc.MarcarItem(tec, v.Id, 0, true);
        Assert.True(l[0].Feito); Assert.Equal("Técnico Escalado", l[0].Por);
        a.Svc.AdicionarItemChecklist(tec, v.Id, "EPI conferido");
        var tam = Checklist.Ler(a.Db.Viagens.Obter(v.Id)!.Checklist).Count;
        a.Svc.RemoverItemChecklist(tec, v.Id, tam - 1);
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.MarcarItem(outro, v.Id, 1, true));
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.AdicionarItemChecklist(a.Consulta, v.Id, "item"));
        // o resto da viagem continua só para quem edita viagens
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.AlterarStatusViagem(tec, v.Id, Vocab.ViagemAndamento));
    }

    [Fact]
    public async Task Feedback_do_servico_com_anexo_e_permissoes()
    {
        var (a, v, tec, outro) = Base(); using var _a = a;
        var pdf = System.Text.Encoding.ASCII.GetBytes("%PDF-1.4 relatorio");
        Assert.Throws<ValidacaoException>(() => a.Svc.SalvarFeedback(tec, new FeedbackViagem { ViagemId = v.Id, Texto = " " }));
        var f = a.Svc.SalvarFeedback(tec, new FeedbackViagem { ViagemId = v.Id, Texto = "Serviço concluído; troca do mancal feita." });
        var an = await a.Svc.AnexarAsync(tec, "feedback", f.Id, "Relatorio de servico.pdf", new MemoryStream(pdf));
        Assert.Single(a.Svc.AnexosDoFeedback(f.Id));
        Assert.Empty(a.Db.Anexos.Onde(x => x.DonoTipo == "viagem" && x.DonoId == v.Id));      // não se mistura com os documentos da viagem
        // só o arquivo, sem texto
        var soArquivo = a.Svc.SalvarFeedback(tec, new FeedbackViagem { ViagemId = v.Id }, comAnexos: true);
        Assert.Equal("", soArquivo.Texto);
        // quem vê
        Assert.True(a.Svc.PodeAcessar(tec, an)); Assert.True(a.Svc.PodeAcessar(a.Gestao, an));
        Assert.False(a.Svc.PodeAcessar(outro, an)); Assert.False(a.Svc.PodeAcessar(a.Consulta, an));
        Assert.Equal(2, a.Svc.FeedbacksDaViagem(a.Consulta, v.Id).Count);      // consulta lê o texto, sem abrir os arquivos
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.FeedbacksDaViagem(outro, v.Id));
        // quem escreve e altera
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarFeedback(outro, new FeedbackViagem { ViagemId = v.Id, Texto = "não é minha" }));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => a.Svc.AnexarAsync(a.Gestao, "feedback", f.Id, "x.pdf", new MemoryStream(pdf)));
        f.Texto = "Serviço concluído."; Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarFeedback(a.Gestao, f));
        a.Svc.SalvarFeedback(a.Admin, f); Assert.NotNull(a.Db.FeedbacksViagem.Obter(f.Id)!.EditadoEm);
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.RemoverAnexo(outro, an.Id));
        Assert.Contains(a.Svc.EventosDaViagem(v.Id), x => x.Acao == "viagem.feedback");
        // excluir o feedback leva os arquivos; excluir a viagem leva tudo
        a.Svc.ExcluirFeedback(tec, f.Id);
        Assert.Empty(a.Db.Anexos.Onde(x => x.DonoTipo == "feedback" && x.DonoId == f.Id));
        a.Svc.ExcluirViagem(a.Gestao, v.Id);
        Assert.Empty(a.Db.FeedbacksViagem.Onde(x => x.ViagemId == v.Id));
    }
}

public class RelatorioServicoTests
{
    [Fact]
    public async Task Relatorio_do_servico_monta_email_por_desfecho_e_fica_guardado_na_viagem()
    {
        using var a = new Amb(); var t = a.NovoTec("Técnico Escalado"); var p = a.NovaPlanta();
        var v = a.Svc.SalvarViagem(a.Gestao, new Viagem { Projeto = "4500123", Status = Vocab.ViagemConfirmada, TecnicoIds = t.Id, PlantaId = p.Id }, new(),
            new() { new Atendimento { PlantaId = p.Id, IniPrev = Amb.Fut(3), FimPrev = Amb.Fut(4, 17), TecnicoIds = t.Id } });
        var tec = new Ator { Login = "tec1", Nome = "Técnico Escalado", Papel = Roles.Tecnico, TecnicoId = t.Id };
        var outro = new Ator { Login = "tec2", Papel = Roles.Tecnico, TecnicoId = "x" };

        // finalizado: 3 destinatários, assunto simples, sem bloco de texto
        var r = a.Svc.RascunhoRelatorio(tec, v.Id, RelatorioServico.Finalizado);
        Assert.Equal("Ordem de serviço-4500123", r.Assunto);
        Assert.Equal(3, r.Para.Split(';').Length); Assert.DoesNotContain("adriana", r.Para);
        var html = RelatorioServico.Html(r);
        Assert.Contains("Segue anexo o relatório de serviços em anexo.", html); Assert.Contains("Anexo formulário do powra star.", html); Assert.Contains("Atenciosamente,", html);
        Assert.DoesNotContain("Oportunidade", html);

        // oportunidade: + adriana, sufixo no assunto e o texto digitado no corpo
        r = a.Svc.RascunhoRelatorio(tec, v.Id, RelatorioServico.Oportunidade, "Cliente quer orçamento de rolamentos.");
        Assert.Equal("Ordem de serviço-4500123- Oportunidade de Venda", r.Assunto);
        Assert.Contains("adriana.slomp@chartindustries.com", r.Para); Assert.Equal(4, r.Para.Split(';').Length);
        Assert.Contains("<b>Oportunidade de negócios:</b><br>Cliente quer orçamento de rolamentos.", System.Net.WebUtility.HtmlDecode(RelatorioServico.Html(r)));

        // ocorrência
        r = a.Svc.RascunhoRelatorio(tec, v.Id, RelatorioServico.Ocorrencia, "Área liberada com 4 h de atraso.");
        Assert.Equal("Ordem de serviço-4500123- Ocorrência", r.Assunto);
        Assert.Contains("<b>Ocorrência:</b>", System.Net.WebUtility.HtmlDecode(RelatorioServico.Html(r)));

        // o que falta antes de enviar
        var vazio = a.Svc.RascunhoRelatorio(tec, v.Id, RelatorioServico.Oportunidade, "");
        var falta = RelatorioServico.Pendencias(vazio, temRelatorio: false, temPowra: false);
        Assert.Contains("Anexe o relatório de serviços.", falta); Assert.Contains("Anexe o formulário POWRA STAR.", falta); Assert.Contains("Descreva a oportunidade de venda.", falta);
        Assert.Empty(RelatorioServico.Pendencias(r, true, true));
        r.Para += "; nao-e-email"; Assert.Contains(RelatorioServico.Pendencias(r, true, true), x => x.StartsWith("E-mail inválido"));
        r.Para = a.Svc.RascunhoRelatorio(tec, v.Id, RelatorioServico.Ocorrencia).Para;

        // só quem participa da viagem
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.RascunhoRelatorio(outro, v.Id, RelatorioServico.Finalizado));
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.RascunhoRelatorio(a.Consulta, v.Id, RelatorioServico.Finalizado));

        // registrar: vira feedback com o desfecho, marca POWRA, vai para o histórico; segundo envio não duplica
        var f = a.Svc.RegistrarRelatorio(tec, v.Id, r, "aberto no Outlook", marcarPowra: true);
        await a.Svc.AnexarAsync(tec, "feedback", f.Id, "Relatorio.docx", new MemoryStream(new byte[] { 0x50, 0x4B, 0x03, 0x04, 1, 2, 3 }));
        await a.Svc.AnexarAsync(tec, "feedback", f.Id, "POWRA.pdf", new MemoryStream(System.Text.Encoding.ASCII.GetBytes("%PDF-1.4 powra")));
        a.Svc.RegistrarRelatorio(tec, v.Id, r, "gerado (.eml)", marcarPowra: true, feedbackId: f.Id);
        var lista = a.Svc.FeedbacksDaViagem(tec, v.Id);
        Assert.Single(lista);
        Assert.Equal(RelatorioServico.Ocorrencia, lista[0].Tipo); Assert.Equal("Ordem de serviço-4500123- Ocorrência", lista[0].Assunto);
        Assert.Equal("aberto no Outlook · gerado (.eml)", lista[0].Envio);
        Assert.Equal(2, a.Svc.AnexosDoFeedback(f.Id).Count);
        Assert.True(Checklist.Ler(a.Db.Viagens.Obter(v.Id)!.Checklist).Single(i => i.Texto == Checklist.ItemPowra).Feito);
        Assert.Contains(a.Svc.EventosDaViagem(v.Id), x => x.Acao == "viagem.relatorio");
        Assert.Throws<ValidacaoException>(() => a.Svc.RegistrarRelatorio(tec, v.Id, new RelatorioServico.Rascunho { Tipo = RelatorioServico.Oportunidade, Para = "a@b.com", Assunto = "x" }, "x", false));

        // e-mail .eml com os anexos
        var eml = System.Text.Encoding.UTF8.GetString(EmailOs.Eml(r.Para, "", r.Assunto, RelatorioServico.Html(r), RelatorioServico.TextoSimples(r),
            new[] { ("POWRA.pdf", "application/pdf", new byte[] { 1, 2 }) }));
        Assert.Contains("X-Unsent: 1", eml); Assert.Contains("To: Demis.Buffulin@chartindustries.com, Rayssa.Costa@chartindustries.com", eml);

        // destinatários configuráveis (administrador)
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarDestinatariosRelatorio(tec, "a@b.com", ""));
        Assert.Throws<ValidacaoException>(() => a.Svc.SalvarDestinatariosRelatorio(a.Admin, "a@b.com; errado", ""));
        a.Svc.SalvarDestinatariosRelatorio(a.Admin, "a@b.com;A@B.com; c@d.com", "e@f.com");
        Assert.Equal("a@b.com; c@d.com", a.Svc.DestinatariosRelatorio().para);
        Assert.Equal("a@b.com; c@d.com; e@f.com", a.Svc.RascunhoRelatorio(tec, v.Id, RelatorioServico.Oportunidade).Para);
    }

    [Fact]
    public void Destinatarios_do_relatorio_sao_de_cada_BU_e_nao_mudam_os_das_outras()
    {
        using var a = new Amb(); var t = a.NovoTec("Técnico Escalado"); var p = a.NovaPlanta();
        var v = a.Svc.SalvarViagem(a.Gestao, new Viagem { Projeto = "4500777", Status = Vocab.ViagemConfirmada, TecnicoIds = t.Id, PlantaId = p.Id }, new(),
            new() { new Atendimento { PlantaId = p.Id, IniPrev = Amb.Fut(3), FimPrev = Amb.Fut(4, 17), TecnicoIds = t.Id } });
        var tec = new Ator { Login = "tec1", Nome = "Técnico Escalado", Papel = Roles.Tecnico, TecnicoId = t.Id };

        a.Svc.SalvarDestinatariosRelatorio(a.Admin, "HSA", "brasil@b.com", "venda-br@b.com");
        // a HCHL ainda sem os próprios: usa os da HSA, como antes
        Assert.False(a.Svc.DestinatariosProprios("HCHL"));
        Assert.Equal("brasil@b.com", a.Svc.DestinatariosRelatorio("HCHL").para);

        a.Svc.SalvarDestinatariosRelatorio(a.Admin, "HCHL", "chile@b.com", "");
        a.Svc.SalvarDestinatariosRelatorio(a.Admin, "HPU", "peru@b.com", "venda-pe@b.com");
        Assert.True(a.Svc.DestinatariosProprios("HCHL"));
        Assert.Equal(("brasil@b.com", "venda-br@b.com"), a.Svc.DestinatariosRelatorio("HSA"));
        Assert.Equal(("chile@b.com", ""), a.Svc.DestinatariosRelatorio("HCHL"));
        Assert.Equal(("peru@b.com", "venda-pe@b.com"), a.Svc.DestinatariosRelatorio("HPU"));

        // mudar a HSA não mexe nas outras
        a.Svc.SalvarDestinatariosRelatorio(a.Admin, "HSA", "outro@b.com", "");
        Assert.Equal("chile@b.com", a.Svc.DestinatariosRelatorio("HCHL").para);
        Assert.Equal("peru@b.com", a.Svc.DestinatariosRelatorio("HPU").para);

        // o relatório da viagem usa os da BU dela (sem BU = HSA)
        Assert.Equal("outro@b.com", a.Svc.RascunhoRelatorio(tec, v.Id, RelatorioServico.Finalizado).Para);
        var vv = a.Db.Viagens.Obter(v.Id)!; vv.BU = "HPU"; a.Db.Viagens.Salvar(vv, "teste");
        Assert.Equal("peru@b.com; venda-pe@b.com", a.Svc.RascunhoRelatorio(tec, v.Id, RelatorioServico.Oportunidade, "Cliente quer orçamento.").Para);
    }
}

public class ClassificacaoETraineeTests
{
    [Fact]
    public void Classificacao_padrao_e_digitada_fica_para_as_proximas_viagens()
    {
        using var a = new Amb(); var t = a.NovoTec(); var p = a.NovaPlanta();
        Assert.Equal(new[] { "NB", "AFM", "SV", "Visita comercial", "Visita técnica" }, a.Svc.Classificacoes());
        Viagem Nova(string c) => a.Svc.SalvarViagem(a.Gestao, new Viagem { Projeto = "P1", Classificacao = c, Status = Vocab.ViagemRascunho, TecnicoIds = t.Id, PlantaId = p.Id }, new(),
            new() { new Atendimento { PlantaId = p.Id, IniPrev = Amb.Fut(3), FimPrev = Amb.Fut(3, 17), TecnicoIds = t.Id } });
        Assert.Equal("AFM", Nova(" afm ").Classificacao);                 // usa a grafia já conhecida
        Assert.Equal("Visita técnica", Nova("visita TECNICA").Classificacao);
        Assert.Equal("Treinamento cliente", Nova("Treinamento  cliente").Classificacao);
        Assert.Contains("Treinamento cliente", a.Svc.Classificacoes());     // digitada: passa a ser oferecida
        Nova("treinamento cliente");
        Assert.Single(a.Svc.Classificacoes(), c => c == "Treinamento cliente");
        Assert.Equal("", Nova("").Classificacao);                          // opcional
    }
}

public class VersaoAntigaTests
{
    [Fact]
    public void Gravacao_de_versao_antiga_sem_a_coluna_nao_apaga_o_campo_novo()
    {
        using var a = new Amb(); var t = a.NovoTec(); var p = a.NovaPlanta();
        var v = a.Svc.SalvarViagem(a.Gestao, new Viagem { Projeto = "P1", Classificacao = "AFM", Status = Vocab.ViagemRascunho, TecnicoIds = t.Id, PlantaId = p.Id }, new(),
            new() { new Atendimento { PlantaId = p.Id, IniPrev = Amb.Fut(3), FimPrev = Amb.Fut(3, 17), TecnicoIds = t.Id } });
        // outra máquina com a versão anterior do programa altera a mesma viagem: grava a linha SEM a coluna Classificacao
        var linha = a.Db.Store.ReadAll("viagens").Single(r => r["Id"] == v.Id);
        linha.Remove("Classificacao"); linha["Obs"] = "alterada pela versão antiga";
        a.Db.Store.WriteBatch("viagens", new[] { linha.Select(kv => new KeyValuePair<string, string?>(kv.Key, kv.Value)).ToList() });
        a.Db.Viagens.Recarregar();
        var lida = a.Db.Viagens.Obter(v.Id)!;
        Assert.Equal("alterada pela versão antiga", lida.Obs);      // a alteração da versão antiga vale
        Assert.Equal("AFM", lida.Classificacao);                    // e o campo que ela não conhece continua lá
        Assert.Equal(a.Db.Store.ReadAll("viagens").Single(r => r["Id"] == v.Id).Keys.Count, a.Db.Store.ReadAll("viagens").Single(r => r["Id"] == v.Id).Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.DoesNotContain(a.Db.Store.ReadAll("viagens").Single(r => r["Id"] == v.Id).Keys, k => k.Contains(":") || k.Contains("filename"));
        // limpar de propósito (versão nova) continua funcionando
        lida.Classificacao = ""; a.Db.Viagens.Salvar(lida, "x"); a.Db.Viagens.Recarregar();
        Assert.Equal("", a.Db.Viagens.Obter(v.Id)!.Classificacao);
        // e a compactação não perde nada
        a.Db.Viagens.Salvar(new Func<Viagem>(() => { var x = a.Db.Viagens.Obter(v.Id)!; x.Classificacao = "SV"; return x; })(), "x");
        var l2 = a.Db.Store.ReadAll("viagens").Single(r => r["Id"] == v.Id); l2.Remove("Classificacao");
        a.Db.Store.WriteBatch("viagens", new[] { l2.Select(kv => new KeyValuePair<string, string?>(kv.Key, kv.Value)).ToList() });
        a.Db.Store.Compact("viagens");
        a.Db.Viagens.Recarregar();
        Assert.Equal("SV", a.Db.Viagens.Obter(v.Id)!.Classificacao);
    }
}

public class PeriodoNaEmpresaTests
{
    [Fact]
    public void Inicio_e_saida_definem_os_dias_em_que_o_tecnico_conta()
    {
        using var a = new Amb();
        var t = a.NovoTec(); t = a.Db.Tecnicos.Obter(t.Id)!;
        t.DataInicio = new DateTime(2026, 2, 10); t.DataSaida = new DateTime(2026, 1, 1);
        Assert.Throws<ValidacaoException>(() => a.Svc.SalvarTecnico(a.Gestao, t));         // saída antes do início
        t.DataSaida = new DateTime(2026, 6, 30);
        var s = a.Svc.SalvarTecnico(a.Gestao, t);
        Assert.False(s.Ativo);                                                              // a saída já passou: fica inativo
        Assert.False(s.NaEmpresaEm(new DateTime(2026, 1, 15)));                             // ainda não tinha entrado
        Assert.True(s.NaEmpresaEm(new DateTime(2026, 2, 10)));
        Assert.True(s.NaEmpresaEm(new DateTime(2026, 6, 30)));
        Assert.False(s.NaEmpresaEm(new DateTime(2026, 7, 1)));                              // já tinha saído
        // sem saída: vale o "ativo"; inativo sem data de saída não conta
        var u = new Tecnico { Ativo = true, DataInicio = new DateTime(2025, 1, 1) };
        Assert.True(u.NaEmpresaEm(new DateTime(2026, 11, 12)));
        u.Ativo = false; Assert.False(u.NaEmpresaEm(new DateTime(2026, 11, 12)));
        Assert.True(new Tecnico { Ativo = true }.NaEmpresaEm(new DateTime(2020, 1, 1)));   // sem início: sempre esteve
    }
}

public class BuTests
{
    [Fact]
    public void Viagem_tem_BU_e_usuario_so_enxerga_e_grava_as_BUs_dele()
    {
        using var a = new Amb(); var t = a.NovoTec(); var p = a.NovaPlanta();
        Viagem Nova(Ator quem, string bu) => a.Svc.SalvarViagem(quem, new Viagem { Projeto = "P" + bu, BU = bu, Status = Vocab.ViagemRascunho, TecnicoIds = t.Id, PlantaId = p.Id }, new(),
            new() { new Atendimento { PlantaId = p.Id, IniPrev = Amb.Fut(3), FimPrev = Amb.Fut(3, 17), TecnicoIds = t.Id } });
        var br = Nova(a.Gestao, "HSA"); var cl = Nova(a.Gestao, "HCHL"); var pe = Nova(a.Gestao, "HPU");
        Assert.Throws<ValidacaoException>(() => Nova(a.Gestao, "XYZ"));
        var antiga = a.Svc.SalvarViagem(a.Gestao, new Viagem { Projeto = "P0", Status = Vocab.ViagemRascunho, TecnicoIds = t.Id, PlantaId = p.Id }, new(), new());
        Assert.Equal("HSA", antiga.BU);                                              // sem BU: HSA

        var chile = new Ator { Login = "cl", Nome = "Chile", Papel = Roles.Controladoria, Bus = new[] { "HCHL" } };
        var snap = a.Svc.Foto(chile);
        // o Chile vê as viagens dele e tudo do Brasil (HSA); a do Peru aparece só porque leva um técnico da HSA
        Assert.Equal(new[] { br.Id, cl.Id, pe.Id, antiga.Id }.OrderBy(x => x), snap.Viagens.Keys.OrderBy(x => x));
        var t2 = a.Svc.SalvarTecnico(a.Gestao, new Tecnico { Nome = "Técnico Peru", BU = "HPU", Cidade = "Lima" });
        var soPeru = a.Svc.SalvarViagem(a.Gestao, new Viagem { Projeto = "PP", BU = "HPU", Status = Vocab.ViagemRascunho, TecnicoIds = t2.Id, PlantaId = p.Id }, new(), new());
        Assert.False(a.Svc.Foto(chile).Viagens.ContainsKey(soPeru.Id));                 // viagem só do Peru: o Chile não vê
        Assert.Equal(5, a.Svc.Foto(a.Gestao).Viagens.Count);                        // sem BU no login = todas
        // não grava viagem de outra BU nem cria nela
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.AlterarStatusViagem(chile, br.Id, Vocab.ViagemPlanejada));
        Assert.Throws<UnauthorizedAccessException>(() => Nova(chile, "HPU"));
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarNota(chile, new NotaViagem { ViagemId = br.Id, Texto = "não pode" }));
        Assert.Equal("HCHL", a.Svc.SalvarViagem(chile, new Viagem { Projeto = "PX", Status = Vocab.ViagemRascunho, TecnicoIds = t.Id, PlantaId = p.Id }, new(), new()).BU);   // a única BU dele
        a.Svc.AlterarStatusViagem(chile, cl.Id, Vocab.ViagemPlanejada);
        // usuário guarda BUs e idioma
        var u = a.Svc.SalvarUsuario(a.Admin, new Usuario { Id = "camila", Nome = "Camila", Papel = Roles.Controladoria, Bus = "HCHL,XYZ,HPU", Idioma = "es" }, "senha-forte-1");
        Assert.Equal("HCHL,HPU", u.Bus); Assert.Equal("es", u.Idioma);
    }
}

public class IdiomaTests
{
    [Fact]
    public void Traduz_texto_exato_modelo_com_valores_e_mantem_portugues_sem_traducao()
    {
        Assert.Equal("Guardar", Idiomas.Traduzir("Salvar", "es"));
        Assert.Equal(" Guardar ", Idiomas.Traduzir(" Salvar ", "es"));
        Assert.Equal("Salvar", Idiomas.Traduzir("Salvar", "pt"));
        Assert.Equal("3 de 17 ítems completados", Idiomas.Traduzir("3 de 17 itens concluídos", "es"));
        Assert.Equal("Estado: Planificada", Idiomas.Traduzir("Status: Planejada", "es"));     // o valor também é traduzido
        Assert.Equal("Texto sem tradução", Idiomas.Traduzir("Texto sem tradução", "es"));
        Assert.Equal("Conflicto: Estado: Planificada", Idiomas.Traduzir("Conflito: Status: Planejada", "es"));   // frase dentro de frase
        Assert.True(Idiomas.Quantidade("es") > 0);
    }
}

public class BuTecnicoTests
{
    [Fact]
    public void Tecnico_de_outra_BU_some_das_listas_e_nao_pode_ser_alterado()
    {
        using var a = new Amb(); var p = a.NovaPlanta();
        var br = a.NovoTec("Técnico Brasil");
        var cl = a.Svc.SalvarTecnico(a.Gestao, new Tecnico { Nome = "Técnico Chile", BU = "HCHL", Cidade = "Santiago" });
        Assert.Equal("HSA", a.Db.Tecnicos.Obter(br.Id)!.BU);                  // sem BU: HSA
        var chile = new Ator { Login = "cl", Nome = "Chile", Papel = Roles.Gestao, Bus = new[] { "HCHL" } };
        var snap = a.Svc.Foto(chile);
        Assert.Equal(new[] { br.Id, cl.Id }.OrderBy(x => x), snap.Tecnicos.Keys.OrderBy(x => x));      // o Chile vê tudo do Brasil
        var peru = new Ator { Login = "pe", Nome = "Peru", Papel = Roles.Gestao, Bus = new[] { "HPU" } };
        Assert.Equal(new[] { br.Id }, a.Svc.Foto(peru).Tecnicos.Keys.ToArray());                         // e o Peru não vê o Chile
        // viagem da BU Chile com técnico do Brasil emprestado
        var v = a.Svc.SalvarViagem(a.Gestao, new Viagem { Projeto = "P1", BU = "HCHL", Status = Vocab.ViagemRascunho, TecnicoIds = br.Id + "," + cl.Id, PlantaId = p.Id }, new(),
            new() { new Atendimento { PlantaId = p.Id, IniPrev = Amb.Fut(3), FimPrev = Amb.Fut(3, 17), TecnicoIds = br.Id + "," + cl.Id } });
        snap = a.Svc.Foto(chile);
        Assert.Equal("Técnico Brasil", snap.NomeTecnico(br.Id)); Assert.NotNull(snap.Tecnico(br.Id));
        // vê, mas não altera técnico de outra BU, nem cria técnico numa BU que não acessa
        var brCopia = a.Db.Tecnicos.Obter(br.Id)!; brCopia.Obs = "x";
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarTecnico(chile, brCopia));
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarTecnico(chile, new Tecnico { Nome = "Novo", BU = "HSA" }));
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarIndisponibilidade(chile, new Indisponibilidade { TecnicoId = br.Id, Tipo = Vocab.IndFolga, Ini = Amb.Fut(9, 0), Fim = Amb.Fut(10, 0) }));
        Assert.Equal("HCHL", a.Svc.SalvarTecnico(chile, new Tecnico { Nome = "Novo Chile", Cidade = "Santiago" }).BU);     // a única BU dela
        Assert.Throws<ValidacaoException>(() => a.Svc.SalvarTecnico(a.Gestao, new Tecnico { Nome = "X", BU = "ZZ" }));
    }
}

public class FeriasTests
{
    [Fact]
    public void Ferias_mesmo_a_confirmar_nao_deixam_o_tecnico_disponivel()
    {
        using var a = new Amb(); var t = a.NovoTec();
        a.Svc.SalvarIndisponibilidade(a.Gestao, new Indisponibilidade { TecnicoId = t.Id, Tipo = Vocab.IndFerias, Ini = Amb.Fut(-2, 0), Fim = Amb.Fut(10, 0), Provisoria = true });
        var snap = a.Svc.Foto(); var ev = AgendaEngine.Eventos(snap);
        var est = AgendaEngine.EstadoEm(snap, ev, snap.Tecnicos[t.Id], DateTime.UtcNow, DateTime.UtcNow);
        Assert.Equal(Vocab.OpFerias, est.Status);
        var hoje = Tempo.ParaLocal(DateTime.UtcNow, snap.FusoPadrao).Date;
        var dia = Enumerable.Range(1, 7).Select(i => hoje.AddDays(i)).First(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday));
        Assert.Equal("indisponivel", AgendaEngine.Dias(snap, ev, snap.Tecnicos[t.Id], dia, dia)[0].Situacao);
    }
}

public class EnderecoCasaTests
{
    [Theory]
    [InlineData("Rua das Flores, 120 - Centro, Sorocaba - SP, 18010-000", "18010-000", "Sorocaba", "SP")]
    [InlineData("Av. Brasil 500, Contagem/MG", "", "Contagem", "MG")]
    [InlineData("Rodovia MG 050 Km 341 - Taboca", "", "", "")]
    public void Decompoe_endereco_digitado_inteiro(string end, string cep, string cidade, string uf)
    {
        var (c, ci, u, rua) = Geocoder.Decompor(end);
        Assert.Equal(cep, c); Assert.Equal(cidade, ci); Assert.Equal(uf, u); Assert.False(string.IsNullOrWhiteSpace(rua));
    }

    [Fact]
    public void Foto_do_usuario_propria_ou_da_ficha_do_tecnico()
    {
        using var a = new Amb(); var t = a.NovoTec();
        a.Svc.SalvarUsuario(a.Admin, new Usuario { Id = "joao", Nome = "João", Papel = Roles.Tecnico, TecnicoId = t.Id }, "senha-forte-1");
        a.Svc.SalvarUsuario(a.Admin, new Usuario { Id = "maria", Nome = "Maria", Papel = Roles.Controladoria }, "senha-forte-1");
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4 };
        var maria = new Ator { Login = "maria", Nome = "Maria", Papel = Roles.Controladoria };
        a.Svc.DefinirFotoUsuarioAsync(maria, "maria", "eu.png", new MemoryStream(png)).GetAwaiter().GetResult();
        Assert.NotEqual("", a.Svc.FotoDoUsuario("maria"));
        Assert.ThrowsAsync<UnauthorizedAccessException>(() => a.Svc.DefinirFotoUsuarioAsync(maria, "joao", "x.png", new MemoryStream(png))).GetAwaiter().GetResult();
        Assert.Equal("", a.Svc.FotoDoUsuario("joao"));
        a.Svc.DefinirFotoAsync(a.Gestao, t.Id, "t.png", new MemoryStream(png)).GetAwaiter().GetResult();
        Assert.Equal(a.Db.Tecnicos.Obter(t.Id)!.FotoAnexoId, a.Svc.FotoDoUsuario("joao"));       // sem foto própria: usa a da ficha
        Assert.True(a.Svc.PodeAcessar(a.Consulta, a.Db.Anexos.Obter(a.Svc.FotoDoUsuario("maria"))!));
    }
}

public class MapaAssertivoTests
{
    private sealed class Fixo : HttpMessageHandler
    {
        public Func<string, string> Resp = _ => "[]";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(Resp(Uri.UnescapeDataString(r.RequestUri!.Query))) });
    }
    private sealed class Fab : IHttpClientFactory { public HttpMessageHandler H = null!; public HttpClient CreateClient(string n) => new(H); }
    private static Geocoder Geo(Func<string, string> resp) => new(new Fab { H = new Fixo { Resp = resp } },
        new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Geocoding:IntervaloMs"] = "0" }).Build());
    private const string Brasil = "[{\"lat\":\"-10.33\",\"lon\":\"-53.2\",\"display_name\":\"Brasil\",\"place_rank\":4,\"addresstype\":\"country\"}]";
    private const string Rua = "[{\"lat\":\"-19.93\",\"lon\":\"-44.05\",\"display_name\":\"Rua X, Contagem\",\"place_rank\":26,\"addresstype\":\"road\"}]";

    [Fact]
    public async Task Resultado_so_do_pais_nao_vale_como_endereco()
    {
        // o serviço devolve "Brasil" para tudo: nunca vira endereço (era o que punha a Howden no meio do Mato Grosso)
        var r = await Geo(_ => Brasil).BuscarHierarquicoAsync("Brasil", "MG", "", "Rua Inexistente, 10");
        Assert.True(r.Ok); Assert.Equal("pais", r.Nivel);
        Assert.False(Snapshot.Aproveitavel(r.Nivel));
        var r2 = await Geo(q => q.Contains("street=") || q.Contains("q=") ? Rua : Brasil).BuscarHierarquicoAsync("Brasil", "MG", "Contagem", "Rua X, 10");
        Assert.Equal("endereco", r2.Nivel);
    }

    [Fact]
    public async Task Howden_so_entra_no_mapa_com_posicao_exata_e_tecnico_aparece_nela()
    {
        using var a = new Amb(); var t = a.NovoTec();
        var r = await a.Svc.SalvarHowdenAsync(a.Admin, "Howden South America", "Rua Inexistente, 10", "", "MG", "Brasil", null, null, Geo(_ => Brasil));
        Assert.False(r!.Ok); Assert.Null(a.Svc.Foto().HowdenLat);                       // não grava o centro do Brasil
        var s = a.Svc.Foto(); var est = AgendaEngine.EstadoEm(s, AgendaEngine.Eventos(s), s.Tecnicos[t.Id], DateTime.UtcNow, DateTime.UtcNow);
        Assert.Null(est.Lat);                                                            // sem posição exata, não aparece em lugar errado
        await a.Svc.SalvarHowdenAsync(a.Admin, "Howden South America", "Rua X, 10", "Contagem", "MG", "Brasil", -19.9312, -44.0533, null);
        s = a.Svc.Foto(); est = AgendaEngine.EstadoEm(s, AgendaEngine.Eventos(s), s.Tecnicos[t.Id], DateTime.UtcNow, DateTime.UtcNow);
        Assert.Equal(-19.9312, est.Lat); Assert.Equal("exata", est.Precisao);
    }

    [Fact]
    public async Task Confirmar_na_base_usa_a_posicao_cadastrada_da_BU()
    {
        using var a = new Amb(); var t = a.NovoTec();
        // confirmação antiga, só em texto com o nome da empresa (como era feito antes)
        a.Svc.ConfirmarLocal(a.Gestao, t.Id, "", "Howden South America", null, null, "");
        var c = a.Svc.ConfirmarLocal(a.Gestao, t.Id, ConfirmacaoLocal.Howden, "", null, null, "");
        Assert.Equal("Howden South America", c.Texto);
        Assert.All(a.Svc.Foto().Confirmacoes, x => Assert.Null(x.Lat));                  // sem posição exata da empresa: fora do mapa
        await a.Svc.SalvarHowdenAsync(a.Admin, "Howden South America", "Rua X, 10", "Contagem", "MG", "Brasil", -19.9312, -44.0533, null);
        Assert.All(a.Svc.Foto().Confirmacoes, x => Assert.Equal(-19.9312, x.Lat));       // as duas seguem a posição exata cadastrada

        // "em casa" não existe mais: vira a base da BU
        var tt = a.Db.Tecnicos.Obter(t.Id)!; tt.CasaLat = -23.55; tt.CasaLon = -46.63; tt.CasaGeoNivel = "endereco"; a.Db.Tecnicos.Salvar(tt);
        var casa = a.Svc.ConfirmarLocal(a.Gestao, t.Id, ConfirmacaoLocal.Casa, "", null, null, "");
        Assert.Equal(ConfirmacaoLocal.Howden, casa.PlantaId); Assert.Equal("Howden South America", casa.Texto);
        Assert.Equal(-19.9312, a.Svc.Foto().Confirmacoes.Single(x => x.Id == casa.Id).Lat);
    }

    [Fact]
    public void Posicoes_vagas_ja_gravadas_sao_ignoradas_e_revisadas()
    {
        using var a = new Amb(); var t = a.NovoTec();
        var p = a.Db.Plantas.Salvar(new Planta { Nome = "Fábrica", Pais = "Brasil", Estado = "MG", Cidade = "Contagem", Lat = -10.33, Lon = -53.2, GeoStatus = "ok", GeoNivel = "pais" });
        var tt = a.Db.Tecnicos.Obter(t.Id)!; tt.CasaLat = -10.33; tt.CasaLon = -53.2; tt.CasaGeoNivel = "pais"; a.Db.Tecnicos.Salvar(tt);
        var s = a.Svc.Foto();
        Assert.Null(s.Planta(p.Id)!.Lat); Assert.Null(s.Tecnicos[t.Id].CasaLat);         // na tela já não aparecem
        var (np, nc) = a.Svc.RevisarPosicoesVagas();
        Assert.Equal((1, 1), (np, nc));
        Assert.Equal("pendente", a.Db.Plantas.Obter(p.Id)!.GeoStatus); Assert.Null(a.Db.Tecnicos.Obter(t.Id)!.CasaLat);
        Assert.Equal((0, 0), a.Svc.RevisarPosicoesVagas());                              // roda uma vez só
    }

    [Theory]
    [InlineData("-23.5505, -46.6333", -23.5505, -46.6333)]
    [InlineData("-23,5505 -46,6333", -23.5505, -46.6333)]
    [InlineData("https://www.google.com/maps/place/Howden/@-19.9312,-44.0533,17z/data=!3m1!4b1!4m6!3m5!1s0x0:0x0!8m2!3d-19.93125!4d-44.05331", -19.93125, -44.05331)]
    [InlineData("https://www.google.com/maps?q=-19.93,-44.05", -19.93, -44.05)]
    [InlineData("https://www.openstreetmap.org/#map=17/-19.93120/-44.05330", -19.9312, -44.0533)]
    public void Le_coordenadas_de_link_ou_texto(string txt, double lat, double lon)
    {
        var c = ControleTecnico.Logic.Geo.ExtrairCoordenadas(txt);
        Assert.NotNull(c); Assert.Equal(lat, c!.Value.lat, 5); Assert.Equal(lon, c.Value.lon, 5);
    }

    [Fact]
    public void Texto_sem_coordenadas_nao_inventa() => Assert.Null(ControleTecnico.Logic.Geo.ExtrairCoordenadas("Rua das Flores, 120 - Sorocaba"));
}

public class PlannerTests
{
    private static Ator Tec(Tecnico t) => new() { Login = "tec1", Nome = t.Nome, Papel = Roles.Tecnico, TecnicoId = t.Id };
    private static DateTime D(int dias) => PlannerEngine.Dia(DateTime.UtcNow.Date.AddDays(dias));

    [Fact]
    public void Projeto_por_modelo_cria_etapas_encadeadas_e_progresso_vem_das_atividades()
    {
        using var a = new Amb(); var pl = a.NovaPlanta("Usina");
        var p = a.Svc.CriarProjeto(a.Contr, new PlProjeto { Nome = "Revisão geral do compressor C-101", PlantaId = pl.Id, IniPrev = D(0) }, "std_compressor");
        Assert.StartsWith($"PM-{DateTime.UtcNow.Year}-", p.Codigo); Assert.Equal(pl.ClienteId, p.ClienteId);
        var ats = a.Db.PlAtividades.Onde(x => x.ProjetoId == p.Id).OrderBy(x => x.Ordem).ToList();
        Assert.Equal(9, ats.Count); Assert.Equal(ats[0].Id, ats[1].DependeDe);                       // etapas em sequência
        Assert.Equal(ats[^1].FimPrev, a.Db.PlProjetos.Obter(p.Id)!.FimPrev);
        Assert.Equal(0, PlannerEngine.Progresso(p, ats));
        var e1 = ats[0]; e1.Status = PlVocab.AConcluida; a.Svc.SalvarAtividade(a.Contr, e1);
        var ats2 = a.Db.PlAtividades.Onde(x => x.ProjetoId == p.Id);
        var total = ats2.Sum(x => x.Peso);
        Assert.Equal((int)Math.Round(100 * e1.Peso / total), PlannerEngine.Progresso(a.Db.PlProjetos.Obter(p.Id)!, ats2));
        Assert.Equal(PlVocab.PAndamento, a.Db.PlProjetos.Obter(p.Id)!.Status);                    // primeira atividade iniciada → projeto em andamento
        Assert.NotNull(a.Db.PlAtividades.Obter(e1.Id)!.FimReal);                                  // data real separada da prevista
    }

    [Fact]
    public void Dependencias_checklist_obrigatorio_e_material_impedem_conclusao_indevida()
    {
        using var a = new Amb();
        var p = a.Svc.SalvarProjeto(a.Contr, new PlProjeto { Nome = "Troca de mancal", IniPrev = D(0), FimPrev = D(10) });
        var x = a.Svc.SalvarAtividade(a.Contr, new PlAtividade { ProjetoId = p.Id, Nome = "Desmontagem", IniPrev = D(0), FimPrev = D(2) });
        var y = a.Svc.SalvarAtividade(a.Contr, new PlAtividade { ProjetoId = p.Id, Nome = "Montagem", IniPrev = D(3), FimPrev = D(5), DependeDe = x.Id,
            Checklist = PlannerEngine.GravarChecklist(new[] { new PlannerEngine.ItemChecklist { Texto = "Torque conferido", Obrigatorio = true } }) });
        y.Status = PlVocab.AAndamento;
        Assert.Contains("Desmontagem", Assert.Throws<ValidacaoException>(() => a.Svc.SalvarAtividade(a.Contr, y)).Message);   // depende da anterior
        Assert.Throws<ValidacaoException>(() => a.Svc.SalvarAtividade(a.Contr, new PlAtividade { ProjetoId = p.Id, Nome = "Antes da hora", IniPrev = D(1), FimPrev = D(2), DependeDe = x.Id }));
        x = a.Db.PlAtividades.Obter(x.Id)!; x.DependeDe = y.Id;
        Assert.Contains("circular", Assert.Throws<ValidacaoException>(() => a.Svc.SalvarAtividade(a.Contr, x)).Message);
        x = a.Db.PlAtividades.Obter(x.Id)!; x.Status = PlVocab.AConcluida; a.Svc.SalvarAtividade(a.Contr, x);
        var m = a.Svc.SalvarMaterial(a.Contr, new PlMaterial { ProjetoId = p.Id, AtividadeId = y.Id, Descricao = "Rolamento 6310", Quantidade = 2 });
        y = a.Db.PlAtividades.Obter(y.Id)!; y.Status = PlVocab.AConcluida;
        var erro = Assert.Throws<ValidacaoException>(() => a.Svc.SalvarAtividade(a.Contr, y));
        Assert.Contains("Torque conferido", erro.Message); Assert.Contains("Rolamento 6310", erro.Message);
        m.Status = "recebido"; a.Svc.SalvarMaterial(a.Contr, m);
        var ck = PlannerEngine.LerChecklist(y.Checklist); ck[0].Feito = true; y.Checklist = PlannerEngine.GravarChecklist(ck);
        a.Svc.SalvarAtividade(a.Contr, y);
        Assert.Equal(PlVocab.AConcluida, a.Db.PlAtividades.Obter(y.Id)!.Status);
        Assert.Equal(100, PlannerEngine.Progresso(a.Db.PlProjetos.Obter(p.Id)!, a.Db.PlAtividades.Onde(z => z.ProjetoId == p.Id)));
    }

    [Fact]
    public void Atraso_e_alertas_usam_a_mesma_regra_e_projeto_concluido_ou_pausado_nao_conta()
    {
        using var a = new Amb();
        var p = a.Svc.SalvarProjeto(a.Contr, new PlProjeto { Nome = "Preventiva bomba B-2", IniPrev = D(-10), FimPrev = D(-3), Status = PlVocab.PAndamento });
        var at = a.Svc.SalvarAtividade(a.Contr, new PlAtividade { ProjetoId = p.Id, Nome = "Inspeção", IniPrev = D(-10), FimPrev = D(-4), Prioridade = "critica" });
        var d = a.Svc.PlannerDados(a.Contr);
        Assert.True(PlannerEngine.Atrasado(d.Projeto(p.Id)!, d.Hoje)); Assert.Equal(3, PlannerEngine.DiasAtraso(p.FimPrev, d.Hoje));
        var al = PlannerEngine.Alertas(d, d.Projetos);
        Assert.Contains(al, x => x.Chave.StartsWith("patraso:") && x.Nivel == "critico");
        Assert.Contains(al, x => x.Chave.StartsWith("acritsem:"));                                   // crítica sem responsável
        Assert.Equal(al.Count, al.Select(x => x.Chave).Distinct().Count());                          // sem duplicados
        var pp = a.Db.PlProjetos.Obter(p.Id)!; pp.Status = PlVocab.PPausado; a.Svc.SalvarProjeto(a.Contr, pp);
        Assert.False(PlannerEngine.Atrasado(a.Db.PlProjetos.Obter(p.Id)!, d.Hoje));
        pp = a.Db.PlProjetos.Obter(p.Id)!; pp.Status = PlVocab.PConcluido;
        Assert.Throws<ValidacaoException>(() => a.Svc.SalvarProjeto(a.Contr, pp));                  // atividade pendente
        var x = a.Db.PlAtividades.Obter(at.Id)!; x.Status = PlVocab.ACancelada; a.Svc.SalvarAtividade(a.Contr, x);
        pp = a.Db.PlProjetos.Obter(p.Id)!; pp.Status = PlVocab.PConcluido; a.Svc.SalvarProjeto(a.Contr, pp);
        Assert.False(PlannerEngine.Atrasado(a.Db.PlProjetos.Obter(p.Id)!, d.Hoje));
        Assert.Contains(a.Db.Auditorias.Todos(), au => au.Entidade == "plprojeto" && au.EntidadeId == p.Id && au.Resumo.Contains("Concluído"));
    }

    [Fact]
    public void Tecnico_ve_so_onde_participa_e_atualiza_so_o_andamento_das_suas_atividades()
    {
        using var a = new Amb(); var t = a.NovoTec(); var eu = Tec(t);
        var p1 = a.Svc.SalvarProjeto(a.Gestao, new PlProjeto { Nome = "Projeto do técnico", CustoPlanejado = 5000 });
        var p2 = a.Svc.SalvarProjeto(a.Contr, new PlProjeto { Nome = "Projeto de outro" });
        var minha = a.Svc.SalvarAtividade(a.Contr, new PlAtividade { ProjetoId = p1.Id, Nome = "Inspeção", Responsavel = "t:" + t.Id, IniPrev = D(0), FimPrev = D(2) });
        a.Svc.SalvarAtividade(a.Contr, new PlAtividade { ProjetoId = p1.Id, Nome = "Compra", Responsavel = "u:c" });
        var d = a.Svc.PlannerDados(eu);
        Assert.Single(d.Projetos); Assert.Equal(p1.Id, d.Projetos[0].Id);
        Assert.Null(d.Projetos[0].CustoPlanejado);                                                  // sem permissão financeira
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarProjeto(eu, d.Projetos[0]));
        var m = a.Db.PlAtividades.Obter(minha.Id)!; m.Status = PlVocab.AAndamento; m.HorasReal = 3; m.Nome = "Tentou renomear"; m.FimPrev = D(30);
        a.Svc.SalvarAtividade(eu, m);
        var g = a.Db.PlAtividades.Obter(minha.Id)!;
        Assert.Equal(PlVocab.AAndamento, g.Status); Assert.Equal(3, g.HorasReal);
        Assert.Equal("Inspeção", g.Nome); Assert.Equal(D(2), g.FimPrev);                            // planejamento não muda
        var outra = a.Db.PlAtividades.Onde(x => x.Nome == "Compra").Single(); outra.Status = PlVocab.AConcluida;
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarAtividade(eu, outra));
        a.Svc.SalvarProjeto(a.Contr, a.Db.PlProjetos.Obter(p1.Id)!);                                // gestor sem tocar no custo não apaga
        Assert.Equal(5000, a.Db.PlProjetos.Obter(p1.Id)!.CustoPlanejado);
    }

    [Fact]
    public void Edicao_simultanea_e_reprogramacao_validam_e_registram()
    {
        using var a = new Amb();
        var p = a.Svc.SalvarProjeto(a.Contr, new PlProjeto { Nome = "Retrofit painel" });
        var x = a.Svc.SalvarAtividade(a.Contr, new PlAtividade { ProjetoId = p.Id, Nome = "Etapa 1", IniPrev = D(0), FimPrev = D(1) });
        var y = a.Svc.SalvarAtividade(a.Contr, new PlAtividade { ProjetoId = p.Id, Nome = "Etapa 2", IniPrev = D(2), FimPrev = D(3), DependeDe = x.Id });
        var versao = a.Db.PlProjetos.Obter(p.Id)!.AtualizadoEm;
        var outro = a.Db.PlProjetos.Obter(p.Id)!; outro.Obs = "outro usuário"; Thread.Sleep(1100); a.Svc.SalvarProjeto(a.Gestao, outro);
        var meu = a.Db.PlProjetos.Obter(p.Id)!; meu.Obs = "eu";
        Assert.Contains("alterado por", Assert.Throws<ValidacaoException>(() => a.Svc.SalvarProjeto(a.Contr, meu, versao)).Message);
        Assert.Throws<ValidacaoException>(() => a.Svc.ReprogramarAtividade(a.Contr, y.Id, D(0), D(1)));   // antes do fim da anterior
        a.Svc.ReprogramarAtividade(a.Contr, y.Id, D(5), D(7));
        var g = a.Db.PlAtividades.Obter(y.Id)!; Assert.Equal(D(5), g.IniPrev); Assert.NotNull(g.DatasAlteradasEm);
        a.Svc.ExcluirProjeto(a.Contr, p.Id);
        Assert.Empty(a.Db.PlAtividades.Onde(z => z.ProjetoId == p.Id));
    }

    [Fact]
    public void Capacidade_considera_jornada_e_aponta_sobrecarga()
    {
        using var a = new Amb(); var t = a.NovoTec();
        var p = a.Svc.SalvarProjeto(a.Contr, new PlProjeto { Nome = "Parada", Status = PlVocab.PAndamento });
        var seg = DateTime.UtcNow.Date; while (seg.DayOfWeek != DayOfWeek.Monday) seg = seg.AddDays(1);
        while (Feriados.DoPeriodo("", seg, seg.AddDays(4)).Count > 0) seg = seg.AddDays(7);           // semana sem feriado (feriado não conta como capacidade)
        seg = PlannerEngine.Dia(seg);
        a.Svc.SalvarAtividade(a.Contr, new PlAtividade { ProjetoId = p.Id, Nome = "Atividade A", Responsavel = "t:" + t.Id, IniPrev = seg, FimPrev = seg.AddDays(4), HorasEst = 30 });
        a.Svc.SalvarAtividade(a.Contr, new PlAtividade { ProjetoId = p.Id, Nome = "Atividade B", Responsavel = "t:" + t.Id, IniPrev = seg, FimPrev = seg.AddDays(4), HorasEst = 30 });
        var d = a.Svc.PlannerDados(a.Contr);
        var cap = PlannerEngine.Capacidade(d, d.Atividades, seg, seg.AddDays(4)).Single(c => c.Pessoa == "t:" + t.Id);
        Assert.Equal(45, cap.HorasCapacidade);                                                       // 5 dias × 9 h (08–17)
        Assert.Equal(60, cap.HorasPlanejadas, 1); Assert.Equal("sobrecarga", cap.Situacao);
    }

    [Fact]
    public void Capacidade_so_conta_o_periodo_entre_inicio_e_saida_da_ficha()
    {
        using var a = new Amb();
        var seg = DateTime.UtcNow.Date; while (seg.DayOfWeek != DayOfWeek.Monday) seg = seg.AddDays(1);
        while (Feriados.DoPeriodo("", seg, seg.AddDays(4)).Count > 0) seg = seg.AddDays(7);
        seg = PlannerEngine.Dia(seg);
        var t = a.NovoTec(); t.DataInicio = seg.AddDays(2); t.DataSaida = seg.AddDays(3); a.Svc.SalvarTecnico(a.Admin, t);   // na empresa só qua e qui
        var p = a.Svc.SalvarProjeto(a.Contr, new PlProjeto { Nome = "Parada", Status = PlVocab.PAndamento, Responsavel = "t:" + t.Id });
        var d = a.Svc.PlannerDados(a.Contr);
        var cap = PlannerEngine.Capacidade(d, d.Atividades, seg, seg.AddDays(4)).Single(c => c.Pessoa == "t:" + t.Id);
        Assert.Equal(18, cap.HorasCapacidade);                                                       // 2 dias × 9 h
        Assert.False(t.NaEmpresaEm(seg.AddDays(1))); Assert.True(t.NaEmpresaEm(seg.AddDays(2))); Assert.False(t.NaEmpresaEm(seg.AddDays(4)));
    }
}

public class PlannerTelasTests
{
    private static DateTime D(int dias) => PlannerEngine.Dia(DateTime.UtcNow.Date.AddDays(dias));

    [Fact]
    public void Filtros_combinados_visoes_salvas_e_mesmos_registros_em_todas_as_visoes()
    {
        using var a = new Amb(); var pl = a.NovaPlanta("Usina Norte");
        var atrasado = a.Svc.SalvarProjeto(a.Contr, new PlProjeto { Nome = "Parada da caldeira", PlantaId = pl.Id, Prioridade = "critica", IniPrev = D(-20), FimPrev = D(-2), Status = PlVocab.PAndamento });
        var futuro = a.Svc.SalvarProjeto(a.Contr, new PlProjeto { Nome = "Preventiva ventilador", Tipo = "preventiva", IniPrev = D(10), FimPrev = D(20) });
        var concluido = a.Svc.SalvarProjeto(a.Contr, new PlProjeto { Nome = "Retrofit antigo", Tipo = "retrofit", IniPrev = D(-60), FimPrev = D(-30) });
        concluido.Status = PlVocab.PConcluido; a.Svc.SalvarProjeto(a.Contr, concluido);
        a.Svc.SalvarAtividade(a.Contr, new PlAtividade { ProjetoId = futuro.Id, Nome = "Balanceamento do rotor", IniPrev = D(10), FimPrev = D(11) });
        var d = a.Svc.PlannerDados(a.Contr);

        var padrao = new PlFiltro().Projetos(d, null);
        Assert.Equal(2, padrao.Count);                                                       // concluído fica fora por padrão
        Assert.Equal(3, new PlFiltro { Encerrados = true }.Projetos(d, null).Count);
        Assert.Equal(new[] { atrasado.Id }, new PlFiltro { Atrasados = true }.Projetos(d, null).Select(p => p.Id));
        Assert.Equal(new[] { atrasado.Id }, new PlFiltro { Prioridade = "critica", PlantaId = pl.Id }.Projetos(d, null).Select(p => p.Id));
        Assert.Empty(new PlFiltro { Prioridade = "critica", Tipo = "retrofit" }.Projetos(d, null));
        Assert.Equal(new[] { futuro.Id }, new PlFiltro { Busca = "balanceamento" }.Projetos(d, null).Select(p => p.Id));   // busca encontra pela atividade
        Assert.Equal(new[] { futuro.Id }, new PlFiltro { De = D(9), Ate = D(30) }.Projetos(d, null).Select(p => p.Id));

        // visão salva: grava os filtros, volta igual e é só da pessoa
        var f = new PlFiltro { Prioridade = "critica", Atrasados = true };
        var v = a.Svc.SalvarVisao(a.Contr, "Críticas atrasadas", f.Serializar());
        var lido = PlFiltro.Ler(a.Svc.PlannerVisoes(a.Contr).Single(x => x.Id == v.Id).Filtros);
        Assert.True(lido.Atrasados); Assert.Equal("critica", lido.Prioridade);
        Assert.Empty(a.Svc.PlannerVisoes(a.Admin));
        Assert.Equal(2, lido.Chips(d).Count); lido.Remover("prio"); Assert.Single(lido.Chips(d));

        // indicadores: mesmo conjunto filtrado, mesma regra de atraso
        var ind = PlannerRelatorio.Calcular(d, padrao, new PlFiltro().Atividades(d, padrao));
        Assert.Equal(1, ind.Atrasados); Assert.Equal(2, ind.Ativos); Assert.Equal(1, ind.AtivTotal);
    }

    [Fact]
    public void Exportacao_excel_tem_as_abas_e_esconde_custos_sem_permissao()
    {
        using var a = new Amb();
        var p = a.Svc.CriarProjeto(a.Gestao, new PlProjeto { Nome = "Revisão do compressor", IniPrev = D(0), CustoPlanejado = 1000, CustoMateriais = 400 }, "std_ventilador");
        var d = a.Svc.PlannerDados(a.Gestao); var ps = d.Projetos;
        using var wb = new ClosedXML.Excel.XLWorkbook(new MemoryStream(PlannerRelatorio.Excel(d, ps, d.Atividades, true, "")));
        Assert.Equal(new[] { "Indicadores", "Projetos", "Atividades", "Materiais", "Pendências", "Por responsável" }, wb.Worksheets.Select(w => w.Name));
        Assert.Equal(7, wb.Worksheet("Atividades").LastRowUsed()!.RowNumber());               // cabeçalho + 6 etapas
        Assert.Contains("Custo planejado", wb.Worksheet("Projetos").Row(1).CellsUsed().Select(c => c.GetString()));
        var dc = a.Svc.PlannerDados(a.Contr);                                                   // controladoria: sem permissão financeira
        Assert.Null(dc.Projetos.Single().CustoPlanejado);
        using var wb2 = new ClosedXML.Excel.XLWorkbook(new MemoryStream(PlannerRelatorio.Excel(dc, dc.Projetos, dc.Atividades, false, "")));
        Assert.DoesNotContain("Custo planejado", wb2.Worksheet("Projetos").Row(1).CellsUsed().Select(c => c.GetString()));
    }
}

[Collection("EstadoGlobal")]
public class CoresOcupacaoTests
{
    private static Evento Ev(string id, string tipo, string fonte, DateTime ini, DateTime fim) =>
        new() { Id = id, ViagemId = "v1", TecnicoId = "t1", Tipo = tipo, Fonte = fonte, Ini = ini, Fim = fim, Status = "confirmado" };

    [Fact]
    public void Viagem_conta_os_dias_entre_os_compromissos_menos_a_pausa_em_casa()
    {
        var d = new DateTime(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc);
        var evs = new List<Evento>
        {
            Ev("a", Vocab.EvIda, "trecho", d.AddHours(8), d.AddHours(12)),                         // seg: ida
            Ev("b", Vocab.EvAtendimento, "atend", d.AddDays(2).AddHours(8), d.AddDays(2).AddHours(17)),   // qua: planta
            Ev("c", Vocab.EvRetorno, "trecho", d.AddDays(3).AddHours(8), d.AddDays(3).AddHours(12)),      // qui: volta para casa
            Ev("e", Vocab.EvIda, "trecho", d.AddDays(7).AddHours(8), d.AddDays(7).AddHours(12)),          // seg seguinte: nova ida
        };
        var est = AgendaEngine.Estadias(evs);
        Assert.Equal(2, est.Count);                                                                   // seg→qua e qua→qui; a pausa em casa não
        Assert.Contains(est, x => x.Ini == d.AddHours(12) && x.Fim == d.AddDays(2).AddHours(8) && x.EhViagem);
        Assert.DoesNotContain(est, x => x.Ini >= d.AddDays(3).AddHours(12) && x.Fim <= d.AddDays(7).AddHours(8));
    }

    [Fact]
    public void Compromisso_pessoal_fica_fora_da_conta_e_cores_sao_configuraveis()
    {
        using var a = new Amb();
        var pessoal = a.Svc.CriarTipoCompromisso(a.Contr, "Compromisso pessoal");
        var trein = a.Svc.CriarTipoCompromisso(a.Contr, "Treinamento");
        a.Svc.Foto();
        Assert.Equal(Vocab.OcupAusente, Vocab.ModoOcupacao(pessoal));
        Assert.Equal(Vocab.OcupOcupado, Vocab.ModoOcupacao(trein));
        Assert.Equal(Vocab.OcupAusente, Vocab.ModoOcupacao(Vocab.IndFerias));
        Assert.Equal(Vocab.CorPadrao(Vocab.EvBloqueio), Vocab.Cor(trein));                     // sem configuração: cor de bloqueio
        a.Svc.SalvarTiposAgenda(a.Contr, new[] { (trein, "#12ab34", Vocab.OcupLivre), (Vocab.EvAtendimento, "#0000ff", "") });
        a.Svc.Foto();
        Assert.Equal("#12ab34", Vocab.Cor(trein)); Assert.Equal(Vocab.OcupLivre, Vocab.ModoOcupacao(trein)); Assert.Equal("#0000ff", Vocab.Cor(Vocab.EvAtendimento));
        Assert.Throws<ValidacaoException>(() => a.Svc.SalvarTiposAgenda(a.Contr, new[] { (trein, "vermelho", "") }));
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarTiposAgenda(a.Consulta, new[] { (trein, "#000000", "") }));
        // o compromisso leva o tipo original no evento (cor e regra de ocupação)
        var t = a.NovoTec();
        var i = a.Svc.SalvarIndisponibilidade(a.Contr, new Indisponibilidade { TecnicoId = t.Id, Tipo = trein, Ini = Amb.Fut(3), Fim = Amb.Fut(3, 17) });
        var ev = AgendaEngine.Eventos(a.Svc.Foto()).Single(e => e.FonteId == i.Id);
        Assert.Equal(trein, ev.ChaveTipo); Assert.Equal("#12ab34", ev.Cor);
        a.Svc.SalvarTiposAgenda(a.Contr, Array.Empty<(string, string, string)>());              // volta tudo ao padrão
        a.Svc.Foto();
    }
}

public class BuAutorizacaoHsaTests
{
    private static Ator Chile => new() { Login = "chile", Nome = "Chile", Papel = Roles.Controladoria, Bus = new[] { "HCHL" } };
    private static Ator Peru => new() { Login = "peru", Nome = "Peru", Papel = Roles.Controladoria, Bus = new[] { "HPU" } };
    private static Ator AdmHsa => new() { Login = "adm.hsa", Nome = "Adm HSA", Papel = Roles.Gestao, Bus = new[] { "HSA" } };

    private static (Amb a, Tecnico br, Tecnico cl, Planta p) Base()
    {
        var a = new Amb(); var br = a.NovoTec("Técnico Brasil"); var p = a.NovaPlanta();
        var cl = a.Svc.SalvarTecnico(a.Admin, new Tecnico { Nome = "Técnico Chile", Cidade = "Santiago", BU = "HCHL" });
        a.Svc.SalvarUsuario(a.Admin, new Usuario { Id = "adm.hsa", Nome = "Adm HSA", Papel = Roles.Gestao, Bus = "HSA", AutorizaHsa = true }, "senha-forte-1");
        return (a, br, cl, p);
    }
    private static Viagem Nova(Amb a, Ator quem, string bu, string tecs, string plantaId, string status = Vocab.ViagemConfirmada, int dia = 3) =>
        a.Svc.SalvarViagem(quem, new Viagem { Projeto = "4500999", BU = bu, Status = status, TecnicoIds = tecs, PlantaId = plantaId }, new(),
            new() { new Atendimento { PlantaId = plantaId, IniPrev = Amb.Fut(dia, 8), FimPrev = Amb.Fut(dia + 2, 17), TecnicoIds = tecs } });

    [Fact]
    public void Chile_e_Peru_veem_o_Brasil_mas_so_alteram_a_propria_BU()
    {
        var (a, br, cl, p) = Base(); using var _a = a;
        var vBr = Nova(a, a.Gestao, "HSA", br.Id, p.Id);
        var snap = a.Svc.Foto(Chile);
        Assert.True(snap.Tecnicos.ContainsKey(br.Id)); Assert.True(snap.Tecnicos.ContainsKey(cl.Id));
        Assert.True(snap.Viagens.ContainsKey(vBr.Id));
        Assert.False(a.Svc.Foto(Peru).Tecnicos.ContainsKey(cl.Id));               // o Peru não vê o Chile
        Assert.True(Chile.VeBu("HSA")); Assert.False(Chile.EditaBu("HSA")); Assert.False(Peru.VeBu("HCHL"));
        // ver não é alterar: viagem e ficha do técnico da HSA ficam só para consulta
        var copia = a.Db.Viagens.Obter(vBr.Id)!.Copia<Viagem>(); copia.Obs = "x";
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarViagem(Chile, copia, new(), a.Db.Atendimentos.Onde(x => x.ViagemId == vBr.Id)));
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.SalvarTecnico(Chile, a.Db.Tecnicos.Obter(br.Id)!));
        Assert.Throws<UnauthorizedAccessException>(() => Nova(a, Chile, "HSA", cl.Id, p.Id));
        Assert.True(a.Svc.VeViagem(Chile, vBr));
    }

    [Fact]
    public void Viagem_do_Chile_com_tecnico_da_HSA_aguarda_autorizacao_e_fica_rascunho()
    {
        var (a, br, cl, p) = Base(); using var _a = a;
        // só técnico do Chile: nada a autorizar
        var v1 = Nova(a, Chile, "HCHL", cl.Id, p.Id, dia: 20);
        Assert.Equal("", v1.AutHsa); Assert.Equal(Vocab.ViagemConfirmada, v1.Status);
        // com técnico da HSA: pendente, rascunho (não bloqueia a agenda), guarda o status pedido
        var v = Nova(a, Chile, "HCHL", $"{cl.Id},{br.Id}", p.Id);
        Assert.Equal("pendente", v.AutHsa); Assert.Equal(Vocab.ViagemRascunho, v.Status); Assert.Equal(Vocab.ViagemConfirmada, v.AutHsaStatusPedido);
        Assert.Contains(a.Svc.AutorizacoesPendentes(), x => x.Id == v.Id);
        Assert.Contains(a.Db.Auditorias.Todos(), x => x.Acao == "viagem.autorizacao.pedir" && x.Resumo.Contains("Técnico Brasil"));
        // a HSA (só HSA) enxerga a viagem do Chile porque leva um técnico dela
        Assert.True(a.Svc.Foto(AdmHsa).Viagens.ContainsKey(v.Id));
        // só a administradora da HSA responde
        Assert.False(a.Svc.PodeAutorizarHsa(Chile)); Assert.False(a.Svc.PodeAutorizarHsa(a.Admin)); Assert.True(a.Svc.PodeAutorizarHsa(AdmHsa));
        Assert.Throws<UnauthorizedAccessException>(() => a.Svc.ResponderAutorizacaoHsa(Chile, v.Id, true, null));
        Assert.Throws<ValidacaoException>(() => a.Svc.ResponderAutorizacaoHsa(AdmHsa, v.Id, false, ""));     // recusa pede motivo
        a.Svc.ResponderAutorizacaoHsa(AdmHsa, v.Id, true, null);
        var ok = a.Db.Viagens.Obter(v.Id)!;
        Assert.Equal("autorizada", ok.AutHsa); Assert.Equal(Vocab.ViagemConfirmada, ok.Status); Assert.Equal(br.Id, ok.AutHsaTecnicos);
        Assert.Empty(a.Svc.AutorizacoesPendentes());
        // salvar de novo pelo Chile não pede outra vez; trocar por outro técnico da HSA pede
        var copia = ok.Copia<Viagem>(); copia.AutHsa = ""; copia.Obs = "ajuste";
        Assert.Equal("autorizada", a.Svc.SalvarViagem(Chile, copia, new(), a.Db.Atendimentos.Onde(x => x.ViagemId == v.Id)).AutHsa);
        var br2 = a.NovoTec("Outro Brasil");
        copia = a.Db.Viagens.Obter(v.Id)!.Copia<Viagem>(); copia.TecnicoIds = $"{cl.Id},{br.Id},{br2.Id}";
        var v2 = a.Svc.SalvarViagem(Chile, copia, new(), a.Db.Atendimentos.Onde(x => x.ViagemId == v.Id));
        Assert.Equal("pendente", v2.AutHsa); Assert.Equal(Vocab.ViagemRascunho, v2.Status);
        // recusa: continua rascunho, com o motivo
        a.Svc.ResponderAutorizacaoHsa(AdmHsa, v.Id, false, "Técnico em férias");
        var rec = a.Db.Viagens.Obter(v.Id)!;
        Assert.Equal("recusada", rec.AutHsa); Assert.Equal(Vocab.ViagemRascunho, rec.Status); Assert.Equal("Técnico em férias", rec.AutHsaMotivo);
        // tirar o técnico recusado volta a valer a autorização anterior
        copia = rec.Copia<Viagem>(); copia.TecnicoIds = $"{cl.Id},{br.Id}";
        Assert.Equal("autorizada", a.Svc.SalvarViagem(Chile, copia, new(), a.Db.Atendimentos.Onde(x => x.ViagemId == v.Id)).AutHsa);
    }

    [Fact]
    public void Quem_e_da_HSA_escala_os_proprios_tecnicos_sem_pedir_e_sem_marcadas_o_admin_autoriza()
    {
        var a = new Amb(); using var _a = a; var br = a.NovoTec("Técnico Brasil"); var p = a.NovaPlanta();
        var v = Nova(a, a.Gestao, "HCHL", br.Id, p.Id);           // gestão sem restrição de BU
        Assert.Equal("", v.AutHsa); Assert.Equal(Vocab.ViagemConfirmada, v.Status);
        Assert.True(a.Svc.PodeAutorizarHsa(a.Admin)); Assert.False(a.Svc.PodeAutorizarHsa(a.Gestao));
        Assert.Throws<ValidacaoException>(() => a.Svc.SalvarUsuario(a.Admin, new Usuario { Id = "cl", Nome = "Cl", Papel = Roles.Gestao, Bus = "HCHL", AutorizaHsa = true }, "senha-forte-1"));
    }

    [Fact]
    public void BUs_padrao_sao_por_usuario_e_podem_ser_varias()
    {
        var a = new Amb(); using var _a = a;
        a.Svc.SalvarUsuario(a.Admin, new Usuario { Id = "chile", Nome = "Chile", Papel = Roles.Controladoria, Bus = "HCHL" }, "senha-forte-1");
        Assert.Equal(new[] { "HCHL" }, a.Svc.BusPadrao(Chile));                              // sem escolha: as BUs da pessoa
        a.Svc.DefinirBusPadrao(Chile, new[] { "HSA" });
        Assert.Equal(new[] { "HSA" }, a.Svc.BusPadrao(Chile));
        Assert.Throws<ValidacaoException>(() => a.Svc.DefinirBusPadrao(Chile, new[] { "HPU" }));   // o Chile não enxerga o Peru
        a.Svc.DefinirBusPadrao(Chile, new[] { "HSA", "HCHL" });                                    // todas as que enxerga = todas
        Assert.Empty(a.Svc.BusPadrao(Chile));
        a.Svc.DefinirBusPadrao(Chile, Array.Empty<string>());
        Assert.Empty(a.Svc.BusPadrao(Chile));

        // administradora da HCHL que cuida também da HPU: abre em HCHL e HPU; a HSA fica a um clique
        var adm = new Ator { Login = "admchl", Nome = "Adm CHL", Papel = Roles.Admin, Bus = new[] { "HCHL", "HPU" } };
        a.Svc.SalvarUsuario(a.Admin, new Usuario { Id = "admchl", Nome = "Adm CHL", Papel = Roles.Admin, Bus = "HCHL,HPU" }, "senha-forte-1");
        Assert.Equal(new[] { "HCHL", "HPU" }, a.Svc.BusPadrao(adm));
        a.Svc.DefinirBusPadrao(adm, new[] { "HPU", "HSA" });
        Assert.Equal(new[] { "HSA", "HPU" }, a.Svc.BusPadrao(adm));                          // na ordem HSA, HCHL, HPU
        Assert.Empty(a.Svc.BusPadrao(a.Admin));                                                 // sem restrição de BU: todas
    }

    [Fact]
    public void Apresentacao_gravada_antes_perde_os_graficos_de_ocupacao_que_viraram_cartoes()
    {
        // ocupação da BU e da equipe agora são cartões do topo: as chaves antigas somem, o resto (e a ordem) fica
        var antiga = AutoEtapas.Ler("{\"Graficos\":[\"cartoes\",\"ocupbu\",\"ocuptec\",\"transporte\",\"semanas\"],\"GraficosConhecidos\":[\"cartoes\",\"situacao\",\"ocupbu\",\"ocuptec\",\"semanas\",\"meses\",\"classificacao\",\"clientes\",\"docs\",\"transporte\"]}");
        Assert.Equal(new[] { "cartoes", "transporte", "semanas" }, antiga.Graficos);
        var regravada = AutoEtapas.Ler(AutoEtapas.Gravar(antiga));
        Assert.DoesNotContain("docs", regravada.Graficos);                  // desmarcado continua desmarcado
    }
}
