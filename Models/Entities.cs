using ControleTecnico.Data;

namespace ControleTecnico.Models;

// Todas as datas/horas de instante são guardadas em UTC. Datas "de calendário"
// (emissão e vencimento de documento) são guardadas como meia-noite UTC do dia.

public class Tecnico : Entity
{
    public string Nome { get; set; } = "";
    public string Matricula { get; set; } = "";
    public string Telefone { get; set; } = "";
    public string Email { get; set; } = "";
    public string Cidade { get; set; } = "";
    public string Estado { get; set; } = "";
    public string Pais { get; set; } = "Brasil";
    /// <summary>Endereço residencial (rua, número, bairro). Com cidade/estado/país forma o local "em casa" no mapa.</summary>
    public string Endereco { get; set; } = "";
    public double? CasaLat { get; set; }
    public double? CasaLon { get; set; }
    /// <summary>Nível encontrado na geocodificação da casa: endereco | cidade | estado | pais | manual.</summary>
    public string CasaGeoNivel { get; set; } = "";
    /// <summary>O que o serviço de mapas encontrou para a casa (para conferir) ou como foi marcada.</summary>
    public string CasaGeoFonte { get; set; } = "";
    /// <summary>Onde o técnico fica quando NÃO está em viagem nem em atendimento: casa | howden.</summary>
    public string LocalBase { get; set; } = "casa";
    public DateTime? LocalBaseDesde { get; set; }
    public string LocalBasePor { get; set; } = "";
    public string OrigemHabitual { get; set; } = "";
    public double? OrigemLat { get; set; }
    public double? OrigemLon { get; set; }
    public string FusoHorario { get; set; } = "America/Sao_Paulo";
    public string EspecialidadeIds { get; set; } = "";   // csv
    public string ServicoIds { get; set; } = "";         // csv
    public string JornadaInicio { get; set; } = "08:00";
    public string JornadaFim { get; set; } = "17:00";
    public string DiasUteis { get; set; } = "1,2,3,4,5"; // DayOfWeek, 0 = domingo
    /// <summary>campo (padrão: sempre na disponibilidade) | esporadico | engenharia | terceiro | fabrica.
    /// Os demais só aparecem na visão quando estão em viagem ou atendimento; cadastro e histórico continuam.</summary>
    public string Perfil { get; set; } = "campo";
    /// <summary>BU do técnico (HSA, HCHL, HPU). Quem não acessa a BU não vê o técnico (mapa, agenda, listas, ficha). Vazia = HSA.</summary>
    public string BU { get; set; } = "";
    /// <summary>Técnico trainee: não entra nos indicadores de ocupação (painel gerencial).</summary>
    public bool Trainee { get; set; }
    /// <summary>Início na Howden e saída (vazia = continua trabalhando). Os indicadores de ocupação de um período
    /// só contam o técnico nos dias em que ele estava na empresa.</summary>
    public DateTime? DataInicio { get; set; }
    public DateTime? DataSaida { get; set; }
    public bool Ativo { get; set; } = true;

    /// <summary>Estava na empresa neste dia? Sem data de saída, vale o "Técnico ativo" (inativo sem data de saída não conta).</summary>
    public bool NaEmpresaEm(DateTime dia) =>
        (DataInicio is null || dia.Date >= DataInicio.Value.Date) && (DataSaida is { } s ? dia.Date <= s.Date : Ativo);
    public string Obs { get; set; } = "";
    public string FotoAnexoId { get; set; } = "";
    public string UsuarioLogin { get; set; } = "";
}

public class Especialidade : Entity { public string Nome { get; set; } = ""; }

public class Servico : Entity
{
    public string Nome { get; set; } = "";
    public string Descricao { get; set; } = "";
    public bool Ativo { get; set; } = true;
}

public class Cliente : Entity
{
    public string Nome { get; set; } = "";
    public string RazaoSocial { get; set; } = "";
    public string Documento { get; set; } = "";
    public string Contato { get; set; } = "";
    public string Telefone { get; set; } = "";
    public string Email { get; set; } = "";
    public string Obs { get; set; } = "";
    public bool Ativo { get; set; } = true;
}

public class Planta : Entity
{
    public string ClienteId { get; set; } = "";
    public string Nome { get; set; } = "";
    public string Pais { get; set; } = "Brasil";
    public string Estado { get; set; } = "";
    public string Cidade { get; set; } = "";
    public string Cep { get; set; } = "";
    public string Rua { get; set; } = "";
    public string Numero { get; set; } = "";
    public string Complemento { get; set; } = "";
    public string EnderecoCompleto { get; set; } = "";
    public string FusoHorario { get; set; } = "America/Sao_Paulo";
    public double? Lat { get; set; }
    public double? Lon { get; set; }
    /// <summary>ok (geocodificada) | manual (corrigida pelo usuário) | pendente.</summary>
    public string GeoStatus { get; set; } = "pendente";
    public string GeoFonte { get; set; } = "";
    /// <summary>Até onde a localização em cascata chegou: endereco | cidade | estado | pais (vazio = manual/pendente).</summary>
    public string GeoNivel { get; set; } = "";
    public DateTime? GeoEm { get; set; }
    /// <summary>Última vez que o serviço de mapas foi consultado para esta planta (achando ou não): a localização automática não repete à toa.</summary>
    public DateTime? GeoTentativaEm { get; set; }
    public string ContatoLocal { get; set; } = "";
    public string Acesso { get; set; } = "";
    public string Obs { get; set; } = "";
    public bool Ativo { get; set; } = true;
    public bool TemCoord => Lat.HasValue && Lon.HasValue;
}

public class Viagem : Entity
{
    public string Codigo { get; set; } = "";
    /// <summary>Número do projeto: é por ele que a equipe controla as viagens.</summary>
    public string Projeto { get; set; } = "";
    /// <summary>BU de origem da viagem: HSA (Brasil), HCHL (Chile) ou HPU (Peru). Vazia (viagens antigas) = HSA.</summary>
    public string BU { get; set; } = "";
    /// <summary>Autorização da HSA para usar técnicos da HSA numa viagem lançada por quem não é da HSA:
    /// "" (não precisa) | pendente | autorizada | recusada. Enquanto pendente, a viagem fica como rascunho.</summary>
    public string AutHsa { get; set; } = "";
    /// <summary>Técnicos da HSA já autorizados nesta viagem (csv). Incluir outro pede nova autorização.</summary>
    public string AutHsaTecnicos { get; set; } = "";
    /// <summary>Status que a pessoa queria dar à viagem (aplicado quando a HSA autoriza).</summary>
    public string AutHsaStatusPedido { get; set; } = "";
    public string AutHsaSolicitadoPor { get; set; } = "";
    public DateTime? AutHsaSolicitadoEm { get; set; }
    public string AutHsaPor { get; set; } = "";
    public DateTime? AutHsaEm { get; set; }
    public string AutHsaMotivo { get; set; } = "";
    /// <summary>Classificação da viagem: NB, AFM, SV, Visita comercial, Visita técnica ou outra digitada (que passa a ser sugerida).</summary>
    public string Classificacao { get; set; } = "";
    /// <summary>Equipamentos atendidos, um por linha.</summary>
    public string Equipamentos { get; set; } = "";
    /// <summary>Login da responsável pela viagem (equipe de controle). "Minhas viagens" filtra por ele.</summary>
    public string ResponsavelLogin { get; set; } = "";
    /// <summary>Cliente que comprou o serviço quando é diferente do cliente final (ex.: um contratista). Opcional.
    /// Escolhido na mesma lista do cliente final (plantas/unidades); o cliente final é a planta onde o técnico vai (PlantaId).</summary>
    public string ContratantePlantaId { get; set; } = "";
    /// <summary>Cliente (empresa) do contratante, preenchido a partir de ContratantePlantaId (para filtros).</summary>
    public string ContratanteId { get; set; } = "";
    /// <summary>Lista de verificação (JSON): itens, feito, quem e quando.</summary>
    public string Checklist { get; set; } = "";
    // ---- e-mail da Ordem de Serviço (textos editados pela equipe, guardados para o próximo envio)
    public string OsCc { get; set; } = "";
    public string OsHotel { get; set; } = "";
    public string OsCarro { get; set; } = "";
    public string OsVoo { get; set; } = "";
    public string OsContato { get; set; } = "";
    public string OsEscopo { get; set; } = "";
    public string OsInfo { get; set; } = "";
    public DateTime? OsGeradoEm { get; set; }
    public string OsGeradoPor { get; set; } = "";
    public string ClienteId { get; set; } = "";
    public string PlantaId { get; set; } = "";       // destino principal
    public string ServicoId { get; set; } = "";
    public string Status { get; set; } = Vocab.ViagemRascunho;
    public string TecnicoIds { get; set; } = "";     // participantes (csv)
    public string Origem { get; set; } = "";
    public string Destino { get; set; } = "";
    public string Responsavel { get; set; } = "";
    public string JanelaInicio { get; set; } = "08:00";
    public string JanelaFim { get; set; } = "17:00";
    public double? HorasPrevistas { get; set; }
    public double? HorasRealizadas { get; set; }
    public string Obs { get; set; } = "";
}

public class Trecho : Entity
{
    public string ViagemId { get; set; } = "";
    public int Ordem { get; set; }
    public string Tipo { get; set; } = Vocab.TrechoIda;
    public string Modal { get; set; } = Vocab.ModalCarro;
    public string TecnicoIds { get; set; } = "";     // vazio = todos da viagem
    public string Origem { get; set; } = "";
    public double? OrigemLat { get; set; }
    public double? OrigemLon { get; set; }
    public string Destino { get; set; } = "";
    public double? DestLat { get; set; }
    public double? DestLon { get; set; }
    public string DestPlantaId { get; set; } = "";
    public string OrigemPlantaId { get; set; } = "";
    public DateTime? PartidaPrev { get; set; }
    public DateTime? ChegadaPrev { get; set; }
    public DateTime? PartidaReal { get; set; }
    public DateTime? ChegadaReal { get; set; }
    public string FusoOrigem { get; set; } = "";
    public string FusoDestino { get; set; } = "";
    public int? DuracaoMin { get; set; }
    /// <summary>informada | estimada | horarios (derivada de saída e chegada).</summary>
    public string DuracaoFonte { get; set; } = "";
    public double? DistanciaKm { get; set; }
    public string Veiculo { get; set; } = "";
    public string Motorista { get; set; } = "";
    public string Companhia { get; set; } = "";
    public string Voo { get; set; } = "";
    public string AeroOrigem { get; set; } = "";
    public string AeroDestino { get; set; } = "";
    public string Reserva { get; set; } = "";        // restrito
    public string Obs { get; set; } = "";
}

public class Atendimento : Entity
{
    public string ViagemId { get; set; } = "";       // vazio = atendimento avulso
    /// <summary>Número do projeto (no atendimento de uma viagem, vazio = o da viagem).</summary>
    public string Projeto { get; set; } = "";
    /// <summary>Equipamentos, um por linha (no atendimento de uma viagem, vazio = os da viagem).</summary>
    public string Equipamentos { get; set; } = "";
    public string TecnicoIds { get; set; } = "";
    public string ClienteId { get; set; } = "";
    public string PlantaId { get; set; } = "";
    public string ServicoId { get; set; } = "";
    public DateTime IniPrev { get; set; }
    public DateTime FimPrev { get; set; }
    public DateTime? IniReal { get; set; }
    public DateTime? FimReal { get; set; }
    public double? HorasPrev { get; set; }
    public double? HorasReal { get; set; }
    public string JanelaInicio { get; set; } = "";
    public string JanelaFim { get; set; } = "";
    /// <summary>Só vale para atendimento avulso; vinculado herda o status da viagem.</summary>
    public string Status { get; set; } = Vocab.ViagemPlanejada;
    public string Obs { get; set; } = "";
    /// <summary>Viagem simples: 0 = serviço principal; 1, 2… = serviços adicionais (opcionais). Partes do mesmo serviço divididas por pausas têm o mesmo número.</summary>
    public int Bloco { get; set; }
}

public class Indisponibilidade : Entity
{
    public string TecnicoId { get; set; } = "";
    public string Tipo { get; set; } = Vocab.IndFerias;
    public DateTime Ini { get; set; }
    public DateTime Fim { get; set; }
    public string Motivo { get; set; } = "";
    public bool Provisoria { get; set; }
}

public class ConfirmacaoLocal : Entity
{
    /// <summary>PlantaId especial: técnico na empresa (posição = endereço da Howden cadastrado).</summary>
    public const string Howden = "@howden";
    /// <summary>PlantaId especial: técnico em casa (posição = casa da ficha).</summary>
    public const string Casa = "@casa";
    public string TecnicoId { get; set; } = "";
    public string PlantaId { get; set; } = "";
    public string Texto { get; set; } = "";
    public double? Lat { get; set; }
    public double? Lon { get; set; }
    public DateTime Quando { get; set; }
    public string Por { get; set; } = "";
    public string Origem { get; set; } = "gestao";   // tecnico | gestao
    public string Obs { get; set; } = "";
}

public class Documento : Entity
{
    public string TecnicoId { get; set; } = "";
    public string Nome { get; set; } = "";
    public string Categoria { get; set; } = "Documento";
    public string Norma { get; set; } = "";
    public string NormaVersao { get; set; } = "";
    public string Emissor { get; set; } = "";
    public DateTime? Emissao { get; set; }
    public DateTime? Vencimento { get; set; }
    public bool SemVencimento { get; set; }
    public string Obs { get; set; } = "";
    public string CadastradoPor { get; set; } = "";
    /// <summary>Todas as versões (renovações) de um mesmo documento partilham a raiz.</summary>
    public string RaizId { get; set; } = "";
    public int Versao { get; set; } = 1;
    public bool Atual { get; set; } = true;
}

public class Anexo : Entity
{
    /// <summary>documento | viagem | tecnico (foto).</summary>
    public string DonoTipo { get; set; } = "";
    public string DonoId { get; set; } = "";
    public string NomeOriginal { get; set; } = "";
    /// <summary>Documentos de viagem: voo | hotel | carro | outro.</summary>
    public string Categoria { get; set; } = "";
    public string ContentType { get; set; } = "";
    public long Tamanho { get; set; }
    public string Chave { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string EnviadoPor { get; set; } = "";
}

public class Requisito : Entity
{
    /// <summary>servico | planta.</summary>
    public string Escopo { get; set; } = "servico";
    public string EscopoId { get; set; } = "";
    public string Nome { get; set; } = "";
    public string Categoria { get; set; } = "";
    public string Norma { get; set; } = "";
    public bool Bloqueia { get; set; } = true;
    public string Obs { get; set; } = "";
}

public class ConfigItem : Entity { public string Valor { get; set; } = ""; }

/// <summary>Registro escrito no histórico da viagem: o que aconteceu, por quem e quando.</summary>
public class NotaViagem : Entity
{
    public string ViagemId { get; set; } = "";
    /// <summary>ocorrencia | cliente | tecnico | logistica | financeiro | outro</summary>
    public string Tipo { get; set; } = "ocorrencia";
    public string Texto { get; set; } = "";
    /// <summary>Quando aconteceu (pode ser diferente de quando foi escrito).</summary>
    public DateTime Quando { get; set; }
    public DateTime EscritoEm { get; set; }
    public string Autor { get; set; } = "";
    public string AutorNome { get; set; } = "";
    public DateTime? EditadoEm { get; set; }
}

/// <summary>Feedback do serviço de uma viagem (escrito pelo técnico escalado ou pela equipe), com anexos próprios
/// (Anexo com DonoTipo "feedback" e DonoId = Id deste registro).</summary>
public class FeedbackViagem : Entity
{
    public string ViagemId { get; set; } = "";
    public string Texto { get; set; } = "";
    public DateTime EscritoEm { get; set; }
    public string Autor { get; set; } = "";
    public string AutorNome { get; set; } = "";
    public DateTime? EditadoEm { get; set; }
    /// <summary>Relatório do serviço: finalizado | oportunidade | ocorrencia. Vazio = feedback livre.</summary>
    public string Tipo { get; set; } = "";
    /// <summary>Relatório do serviço: assunto e destinatários do e-mail, e como saiu ("aberto no Outlook" / "gerado (.eml)").</summary>
    public string Assunto { get; set; } = "";
    public string EnviadoPara { get; set; } = "";
    public string Envio { get; set; } = "";
}

public class Auditoria : Entity
{
    public DateTime Quando { get; set; }
    public string Usuario { get; set; } = "";
    public string Papel { get; set; } = "";
    public string Acao { get; set; } = "";
    public string Entidade { get; set; } = "";
    public string EntidadeId { get; set; } = "";
    public string Resumo { get; set; } = "";
}

public class Usuario : Entity
{
    // Id = login
    public string Nome { get; set; } = "";
    public string Papel { get; set; } = Roles.Consulta;
    public string Hash { get; set; } = "";
    public string Salt { get; set; } = "";
    public string TecnicoId { get; set; } = "";
    public bool Ativo { get; set; } = true;
    /// <summary>Faz parte da equipe de controle de viagens (pode ser responsável por viagens).</summary>
    public bool EquipeControle { get; set; }
    public string FotoAnexoId { get; set; } = "";
    /// <summary>BUs que o usuário enxerga, separadas por vírgula (HSA,HCHL,HPU). Vazio = todas.</summary>
    public string Bus { get; set; } = "";
    /// <summary>Idioma do sistema para o usuário: pt (padrão) ou es.</summary>
    public string Idioma { get; set; } = "";
    /// <summary>BU que a agenda abre filtrada (vazio = todas). A pessoa troca na agenda quando quiser.</summary>
    public string BuPadrao { get; set; } = "";
    /// <summary>Administradora da HSA: autoriza o uso de técnicos da HSA em viagens das outras BUs (HCHL, HPU).</summary>
    public bool AutorizaHsa { get; set; }
}
