using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerTiposDocumentoParaIncluir;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public class ObtenerTiposDocumentoParaIncluirQueryTests
{
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly ContratoAcceso _contrato = ContratoAcceso.Crear(
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);

    public ObtenerTiposDocumentoParaIncluirQueryTests() => _contratos.ListaContratos.Add(_contrato);

    [Fact]
    public async Task El_selector_conserva_los_tres_ambitos_sin_archivados_y_el_orden_del_catalogo()
    {
        var empresa = new TipoDocumento("Acta", null, false, 30, AmbitoAplicacion.Empresa);
        var vehiculo = new TipoDocumento("Seguro", 12, true, 10, AmbitoAplicacion.Vehiculo);
        var trabajador = new TipoDocumento("Carné", 12, true, 20, AmbitoAplicacion.Trabajador);
        var archivado = new TipoDocumento("Póliza anterior", 12, true, 5, AmbitoAplicacion.Empresa);
        archivado.Archivar(null);
        _tipos.ListaTiposDocumento.AddRange([
            empresa, archivado, trabajador, vehiculo,
            new TipoDocumento("Plano", null, false, 15, AmbitoAplicacion.Proyecto),
            new TipoDocumento("Acuerdo", null, false, 25, AmbitoAplicacion.Cliente),
        ]);

        var tipos = await Leer();

        tipos!.Select(t => (t.Id, t.Nombre, t.AmbitoAplicacion)).Should().Equal(
            (vehiculo.Id, vehiculo.Nombre, AmbitoAplicacion.Vehiculo),
            (trabajador.Id, trabajador.Nombre, AmbitoAplicacion.Trabajador),
            (empresa.Id, empresa.Nombre, AmbitoAplicacion.Empresa));
    }

    [Theory]
    [InlineData(GrupoTipoDocumento.HabilitacionesYOficios, SensibilidadDocumental.DatosPersonales, true)]
    [InlineData(GrupoTipoDocumento.HabilitacionesYOficios, SensibilidadDocumental.CategoriaEspecialSalud, false)]
    [InlineData(GrupoTipoDocumento.FormacionPrl, SensibilidadDocumental.DatosPersonales, false)]
    public async Task La_tolerancia_depende_del_grupo_y_de_si_el_tipo_revela_salud(
        GrupoTipoDocumento grupo, SensibilidadDocumental sensibilidad, bool admite)
    {
        var tipo = new TipoDocumento("Acreditación", 12, true, 1, AmbitoAplicacion.Trabajador, sensibilidad: sensibilidad);
        tipo.EstablecerGrupo(grupo);
        _tipos.ListaTiposDocumento.Add(tipo);

        (await Leer())!.Single().AdmiteTolerancia.Should().Be(admite);
    }

    [Fact]
    public async Task Con_el_mismo_orden_desempata_el_nombre_y_despues_el_identificador()
    {
        TipoDocumento Nuevo(string nombre) => new(nombre, null, false, 10, AmbitoAplicacion.Empresa);
        var seguro = Nuevo("Seguro");

        // Por nombre las dos actas van antes del seguro, por identificador van después.
        TipoDocumento ActaConIdMayor()
        {
            var acta = Nuevo("Acta");
            while (acta.Id.CompareTo(seguro.Id) <= 0)
                acta = Nuevo("Acta");
            return acta;
        }

        var gemelos = new[] { ActaConIdMayor(), ActaConIdMayor() }.OrderBy(t => t.Id).ToArray();
        _tipos.ListaTiposDocumento.AddRange([seguro, gemelos[1], gemelos[0]]);

        (await Leer())!.Select(t => t.Id).Should().Equal(gemelos[0].Id, gemelos[1].Id, seguro.Id);
    }

    [Fact]
    public async Task Sin_tipos_elegibles_devuelve_una_lista_vacia()
    {
        (await Leer()).Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public async Task El_contrato_ausente_o_fuera_de_la_cartera_no_da_acceso_al_catalogo()
    {
        _tipos.ListaTiposDocumento.Add(new TipoDocumento("Acta", null, false, 1, AmbitoAplicacion.Empresa));

        (await Leer(contratoId: Guid.NewGuid())).Should().BeNull();
        (await Leer(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid()]))).Should().BeNull();
        (await Leer(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_contrato.ClienteEmpresarialId])))
            .Should().ContainSingle();
    }

    [Fact]
    public async Task Solo_se_listan_los_tipos_con_capacidad_de_gestion_y_desde_el_lado_de_gestion()
    {
        _tipos.ListaTiposDocumento.Add(new TipoDocumento("Acta", null, false, 1, AmbitoAplicacion.Empresa));

        (await Leer(capacidad: null)).Should().BeNull();
        (await Leer(capacidad: CapacidadInbound.LeerInbound)).Should().BeNull();
        (await Leer(new AlcanceDatosServiceFalso(ladoDeGestion: false))).Should().BeNull();
        (await Leer()).Should().ContainSingle();
    }

    [Fact]
    public async Task Al_cerrarse_el_contrato_se_dejan_de_ofrecer_tipos()
    {
        _tipos.ListaTiposDocumento.Add(new TipoDocumento("Acta", null, false, 1, AmbitoAplicacion.Empresa));
        (await Leer()).Should().ContainSingle();

        _contrato.Cancelar(new DateOnly(2025, 12, 1), tieneActividad: false);

        (await Leer()).Should().BeNull();
    }

    [Fact]
    public async Task Un_contrato_rechazado_finalizado_o_suspendido_con_cierre_real_no_ofrece_tipos()
    {
        _tipos.ListaTiposDocumento.Add(new TipoDocumento("Acta", null, false, 1, AmbitoAplicacion.Empresa));
        var inicio = new DateOnly(2026, 1, 1);
        var rechazado = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), inicio, null, null, pendienteDeConfirmar: true);
        rechazado.RechazarPorTenantContratista();
        var finalizado = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), inicio, null, null);
        finalizado.Finalizar(inicio.AddDays(30));
        // Conserva Estado = Suspendido: solo EstadoEfectivo dice que está cerrado.
        var suspendido = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), inicio, null, null);
        suspendido.Suspender();
        _contratos.ListaContratos.AddRange([rechazado, finalizado, suspendido]);
        (await Leer(contratoId: suspendido.Id)).Should().ContainSingle();
        suspendido.Finalizar(inicio.AddDays(30), hoy: inicio.AddDays(10));

        foreach (var contrato in new[] { rechazado, finalizado, suspendido })
            (await Leer(contratoId: contrato.Id)).Should().BeNull(contrato.EstadoEfectivo.ToString());
    }

    private Task<IReadOnlyList<TipoDocumentoParaIncluirDto>?> Leer(
        AlcanceDatosServiceFalso? alcance = null, Guid? contratoId = null, CapacidadInbound? capacidad = CapacidadInbound.GestionarInbound) =>
        Leer(new ObtenerTiposDocumentoParaIncluirQuery(contratoId ?? _contrato.Id), alcance, capacidad);

    private Task<IReadOnlyList<TipoDocumentoParaIncluirDto>?> Leer(
        ObtenerTiposDocumentoParaIncluirQuery consulta, AlcanceDatosServiceFalso? alcance = null,
        CapacidadInbound? capacidad = CapacidadInbound.GestionarInbound) =>
        new ObtenerTiposDocumentoParaIncluirQueryHandler(
                _contratos, _tipos, _centros, alcance ?? new AlcanceDatosServiceFalso(), new AutorizacionInboundSoloCon(capacidad))
            .Handle(consulta, CancellationToken.None);

    [Fact]
    public async Task En_el_alta_decide_el_Centro_visible_porque_el_contrato_aun_no_existe()
    {
        _tipos.ListaTiposDocumento.Add(new TipoDocumento("Acta", null, false, 1, AmbitoAplicacion.Empresa));
        var clienteEmpresarial = Guid.NewGuid();
        var centro = new Centro(clienteEmpresarial, clienteEmpresarial, "Planta Norte");
        _centros.ListaCentros.Add(centro);
        var consulta = ObtenerTiposDocumentoParaIncluirQuery.ParaElAltaEn(centro.Id);

        (await Leer(consulta)).Should().ContainSingle();
        (await Leer(consulta, new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [clienteEmpresarial], centroIdsVisibles: [centro.Id])))
            .Should().ContainSingle();
        (await Leer(consulta, new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid()], centroIdsVisibles: [centro.Id]))).Should().BeNull();
        (await Leer(consulta, new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [clienteEmpresarial], centroIdsVisibles: []))).Should().BeNull();
        (await Leer(consulta, new AlcanceDatosServiceFalso(ladoDeGestion: false))).Should().BeNull();
        (await Leer(consulta, capacidad: CapacidadInbound.LeerInbound)).Should().BeNull();
        (await Leer(ObtenerTiposDocumentoParaIncluirQuery.ParaElAltaEn(Guid.NewGuid()))).Should().BeNull();
    }

    private sealed class AutorizacionInboundSoloCon(CapacidadInbound? concedida) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(capacidad == concedida);
    }
}
