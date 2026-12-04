using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// La aptitud (<see cref="EvaluadorAptitudInbound"/>, la de «Aptos hoy» y la portería) y el informe de cumplimiento del Tenant TCE
/// cuentan lo mismo porque los dos usan <c>ValoradorRequisitoInbound</c>, que resuelve los requisitos por capas (B-15a). Cada caso
/// monta un escenario con un solo requisito de Trabajador y comprueba, con los mismos datos, que el Trabajador es Apto (o en
/// tolerancia) si y solo si el informe cuenta ese requisito al día. Los datos son ficticios.
/// </summary>
public class AptitudEInformeCumplimientoCoincidenTests
{
    // Miércoles 17/11/2026, 11:00 en Madrid (10:00 UTC).
    private static readonly DateTimeOffset Ahora = new(2026, 11, 17, 10, 0, 0, TimeSpan.Zero);

    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Guid _tenantContratista = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly PlantillaRequisitosRepositorioFalso _plantillas = new();
    private readonly PlantillasRequisitosQueryContextFalso _plantillasConsulta;
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly List<EvidenciaInbound> _evidencias = [];
    private readonly Centro _centro;
    private readonly ContratoAcceso _contrato;
    private readonly TipoDocumento _formacion;
    private readonly PlantillaRequisitos _delCentro;
    private readonly RequisitoPlantilla _formacionDelCentro;
    private readonly Guid _pilar = Guid.NewGuid();

    public AptitudEInformeCumplimientoCoincidenTests()
    {
        _plantillasConsulta = new PlantillasRequisitosQueryContextFalso(_plantillas);
        _centro = new Centro(_cliente, Guid.NewGuid(), "Planta Delta Norte");
        _centros.ListaCentros.Add(_centro);
        var montajes = new Empresa("Montajes Moncayo S.L.");
        _empresas.ListaEmpresas.Add(montajes);
        _contrato = ContratoAcceso.Crear(_cliente, _centro.Id, montajes.Id, new DateOnly(2026, 1, 1), null, null);
        _contrato.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(_contrato);

        _formacion = Tipo("Carné de operador de plataforma elevadora", GrupoTipoDocumento.HabilitacionesYOficios,
            SensibilidadDocumental.DatosPersonales);
        // El Centro pide la formación con 12 meses de vigencia y 15 días de tolerancia.
        _delCentro = PlantillaRequisitos.ParaCentro(_centro.Id);
        _formacionDelCentro = Requisito(_delCentro, _formacion, 12, tolerancia: 15);
        _plantillas.Plantillas.Add(_delCentro);
    }

    [Theory]
    [InlineData("2026-06-01", EstadoAptitudInbound.Apto, "vigente para los dos niveles")]
    [InlineData("2025-11-10", EstadoAptitudInbound.NoApto, "en tolerancia para el Centro y vencida para el Cliente: manda el peor")]
    public async Task Con_capas_el_mismo_tipo_del_Centro_y_del_Cliente_da_el_mismo_veredicto_en_la_aptitud_y_en_el_informe(
        string emision, EstadoAptitudInbound esperado, string porQue)
    {
        // El Cliente empresarial pide la misma formación con 6 meses: un solo requisito con dos niveles («Cubre N niveles»).
        var exigencias = PlantillaRequisitos.ParaExigenciasDe(_cliente);
        Requisito(exigencias, _formacion, 6);
        _plantillas.Plantillas.Add(exigencias);
        Dar(_formacion, DateOnly.Parse(emision, System.Globalization.CultureInfo.InvariantCulture));

        await ComprobarQueCoinciden(esperado, porQue);
    }

    [Theory]
    [InlineData(true, EstadoAptitudInbound.Apto)]
    [InlineData(false, EstadoAptitudInbound.NoApto)]
    public async Task Con_No_aplica_vigente_el_requisito_no_bloquea_la_aptitud_y_el_informe_lo_cuenta_al_dia(
        bool conNoAplica, EstadoAptitudInbound esperado)
    {
        // La formación venció hace meses: sin «No aplica» deja al Trabajador No apto y no está al día.
        Dar(_formacion, new DateOnly(2025, 6, 1));
        if (conNoAplica)
            NoAplica(_formacionDelCentro, _pilar);

        await ComprobarQueCoinciden(esperado, conNoAplica ? "«No aplica» cuenta como cumplido (DECISION_LOG 2026-11-26)" : "control");
    }

    [Fact]
    public async Task Con_No_aplica_solo_en_el_nivel_del_Centro_manda_el_nivel_del_Cliente_en_la_aptitud_y_en_el_informe()
    {
        var exigencias = PlantillaRequisitos.ParaExigenciasDe(_cliente);
        Requisito(exigencias, _formacion, 6);
        _plantillas.Plantillas.Add(exigencias);
        // Vigente para el Centro (12 meses) y vencida para el Cliente (6 meses); el «No aplica» quita solo el nivel del Centro.
        Dar(_formacion, new DateOnly(2026, 3, 1));
        NoAplica(_formacionDelCentro, _pilar);

        await ComprobarQueCoinciden(EstadoAptitudInbound.NoApto, "el nivel del Cliente sigue exigido y está vencido");
    }

    [Theory]
    [InlineData("2026-06-01", EstadoAptitudInbound.Apto)]
    [InlineData("2025-11-10", EstadoAptitudInbound.NoApto)]
    public async Task Con_una_evidencia_de_un_tipo_equivalente_la_aptitud_y_el_informe_dan_el_mismo_veredicto(
        string emision, EstadoAptitudInbound esperado)
    {
        // El equivalente es de formación PRL, que no admite tolerancia (R-6 por el tipo que acredita): vencido hace 7 días, No apto.
        var cursoPrl = Tipo("Curso PRL 60 h", GrupoTipoDocumento.FormacionPrl, SensibilidadDocumental.DatosPersonales);
        _plantillasConsulta.Equivalencias.Add(EquivalenciaDocumental.Crear(cursoPrl, _formacionDelCentro));
        Dar(cursoPrl, DateOnly.Parse(emision, System.Globalization.CultureInfo.InvariantCulture));

        await ComprobarQueCoinciden(esperado, "la equivalencia cuenta igual en los dos");
    }

    /// <summary>
    /// Con los mismos datos, el estado del Trabajador en la aptitud es el esperado y el informe cuenta su único requisito al día
    /// si y solo si la aptitud no lo deja No apto.
    /// </summary>
    private async Task ComprobarQueCoinciden(EstadoAptitudInbound esperado, string porQue)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var evidencias = new EvidenciasQueryContextFalso(_evidencias);
        var evaluacion = await new EvaluadorAptitudInbound(_contratos, evidencias, _plantillasConsulta, _tipos, new AlcanceDatosServiceFalso())
            .EvaluarAsync(_centro.Id, null, CancellationToken.None);
        var informe = await new ObtenerInformeCumplimientoInboundQueryHandler(
                _contratos, evidencias, _plantillasConsulta, _tipos, _centros, _empresas, new AlcanceDatosServiceFalso(),
                new AutorizacionInboundQuePermite())
            .Handle(new ObtenerInformeCumplimientoInboundQuery(), CancellationToken.None);

        var estado = evaluacion.Trabajadores.Should().ContainSingle().Subject.Dto.Estado;
        estado.Should().Be(esperado, porQue);
        var alDia = estado != EstadoAptitudInbound.NoApto;
        informe.Total.Should().Be(new RecuentoCumplimientoInbound(0, 0, alDia ? 1 : 0, alDia ? 0 : 1),
            "el informe cuenta el requisito igual que la aptitud lo valora");
    }

    private TipoDocumento Tipo(string nombre, GrupoTipoDocumento grupo, SensibilidadDocumental sensibilidad)
    {
        var tipo = new TipoDocumento(nombre, 12, aplicaVencimientoAutomatico: true, orden: 1, AmbitoAplicacion.Trabajador,
            sensibilidad: sensibilidad);
        tipo.EstablecerGrupo(grupo);
        _tipos.ListaTiposDocumento.Add(tipo);
        return tipo;
    }

    private static RequisitoPlantilla Requisito(PlantillaRequisitos plantilla, TipoDocumento tipo, int meses, int? tolerancia = null) =>
        plantilla.AnadirRequisito(tipo, requisitoBase: null, new AtributosRequisito(
            plantilla.Tipo == TipoPlantillaRequisitos.ExigenciasClienteEmpresarial ? OrigenRequisito.ExigenciaN3 : OrigenRequisito.PropioTenant,
            ModoVigenciaRequisito.Fija, meses, tolerancia, true, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
            AmbitoDocumentoRequisito.GeneralTec));

    private void NoAplica(RequisitoPlantilla requisito, Guid sujeto) =>
        _plantillasConsulta.Excepciones.Add(ExcepcionRequisito.Marcar(
            _contrato.Id, requisito, sujeto, "No subirá a la plataforma elevadora", "Ana Ruiz", "Directora de PRL", Guid.NewGuid(),
            _usuario, new DateOnly(2026, 11, 1), null, new DateOnly(2026, 11, 1)));

    private void Dar(TipoDocumento tipo, DateOnly emision) =>
        _evidencias.Add(EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(_contrato.Id, _tenantContratista, Guid.NewGuid(), Guid.NewGuid()),
            tipo.Id, new EvidenciaInbound.Sujeto(_pilar, "Pilar Sanjuán Aznar", "12345678Z"),
            emision, null, soloConclusionAptitud: false, null,
            new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)),
            _usuario, Ahora.UtcDateTime));

    private sealed class EvidenciasQueryContextFalso(List<EvidenciaInbound> evidencias) : IEvidenciasInboundQueryContext
    {
        public IQueryable<EvidenciaInbound> EvidenciasInbound => new TestAsyncQueryable<EvidenciaInbound>(evidencias.AsQueryable());
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }
}
