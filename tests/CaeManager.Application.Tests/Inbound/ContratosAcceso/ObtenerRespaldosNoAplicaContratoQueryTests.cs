using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentoPorId;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRespaldosNoAplicaContrato;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// Los respaldos elegibles de un «No aplica» (D-23; DL 2026-12-10): los Documentos operativos del Cliente empresarial del
/// contrato, los mismos que Marcar y Editar aceptan. Fuera de la cartera, desde el portal, sin capacidad de gestionar o con un
/// contrato de otro Tenant responde nulo, como si el contrato no existiera. Los datos son ficticios.
/// </summary>
public class ObtenerRespaldosNoAplicaContratoQueryTests
{
    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly DocumentosQueryContextFalso _documentos = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly ContratoAcceso _contrato;
    private readonly TipoDocumento _acta;
    private readonly TipoDocumento _poliza;

    public ObtenerRespaldosNoAplicaContratoQueryTests()
    {
        _contrato = ContratoAcceso.Crear(_cliente, Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
        _contratos.ListaContratos.Add(_contrato);
        _acta = new TipoDocumento("Acta de autorización", null, aplicaVencimientoAutomatico: false, orden: 1, AmbitoAplicacion.Empresa);
        _poliza = new TipoDocumento("Póliza de responsabilidad civil", 12, aplicaVencimientoAutomatico: true, orden: 2, AmbitoAplicacion.Empresa);
        _tipos.ListaTiposDocumento.AddRange([_acta, _poliza]);
    }

    [Fact]
    public async Task Salen_los_Documentos_operativos_del_Cliente_empresarial_del_contrato_con_su_tipo_el_mas_reciente_primero()
    {
        var deEmpresa = Documento.DeEmpresa(_cliente, _poliza.Id, new DateOnly(2026, 10, 1), VigenciaDocumento.NoCaduca, "poliza.pdf");
        var deCliente = Documento.DeCliente(_cliente, _acta.Id, new DateOnly(2026, 11, 20), VigenciaDocumento.NoCaduca, "acta.pdf");
        _documentos.ListaDocumentos.AddRange([deEmpresa, deCliente]);

        var respaldos = await Leer();

        respaldos.Should().NotBeNull();
        respaldos!.Select(r => r.DocumentoId).Should().Equal(deCliente.Id, deEmpresa.Id);
        respaldos[0].Should().Be(new RespaldoNoAplicaDto(deCliente.Id, "Acta de autorización", new DateOnly(2026, 11, 20), null, 1));
        respaldos[1].TipoDocumentoNombre.Should().Be("Póliza de responsabilidad civil");
    }

    [Fact]
    public async Task La_version_de_cada_respaldo_es_la_del_nombre_de_descarga_aunque_haya_una_version_sustituida()
    {
        // Tres Documentos del mismo tipo y la misma emisión: el primero, sustituido por el segundo; el tercero, subido después.
        // Los candidatos son el segundo y el tercero, y su número tiene que ser el del archivo que descarga el usuario (_v2,
        // _v3), no su posición entre los candidatos (1, 2).
        var empresa = new CaeManager.Domain.Empresas.Empresa("Cliente Norte S.L.", "B10380186");
        var contrato = ContratoAcceso.Crear(empresa.Id, Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
        _contratos.ListaContratos.Add(contrato);
        var emision = new DateOnly(2026, 11, 2);
        var v1 = Documento.DeEmpresa(empresa.Id, _poliza.Id, emision, VigenciaDocumento.NoCaduca, "poliza-1.pdf");
        var v2 = Documento.DeEmpresa(empresa.Id, _poliza.Id, emision, VigenciaDocumento.NoCaduca, "poliza-2.pdf");
        var v3 = Documento.DeEmpresa(empresa.Id, _poliza.Id, emision, VigenciaDocumento.NoCaduca, "poliza-3.pdf");
        var alta = typeof(EntidadBase).GetProperty(nameof(EntidadBase.CreadoEnUtc))!;
        alta.SetValue(v1, new DateTime(2026, 11, 2, 8, 0, 0, DateTimeKind.Utc));
        alta.SetValue(v2, new DateTime(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc));
        alta.SetValue(v3, new DateTime(2026, 11, 3, 9, 0, 0, DateTimeKind.Utc));
        v1.SustituirPor(v2, MotivoSustitucionDocumento.SubidaNueva, new DateTime(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc));
        _documentos.ListaDocumentos.AddRange([v3, v1, v2]);

        var respaldos = await Leer(contratoId: contrato.Id);

        respaldos!.Select(r => (r.DocumentoId, r.VersionDelDia)).Should().BeEquivalentTo(new[] { (v2.Id, 2), (v3.Id, 3) });
        var empresas = new EmpresasQueryContextFalso();
        empresas.ListaEmpresas.Add(empresa);
        var cabecera = new ObtenerDocumentoPorIdQueryHandler(
            _documentos, empresas, null!, _tipos, null!, null!, new AlcanceDatosServiceFalso(tieneAccesoTotal: true));
        foreach (var respaldo in respaldos!)
        {
            var descarga = (await cabecera.Handle(new ObtenerDocumentoPorIdQuery(respaldo.DocumentoId), CancellationToken.None))!
                .NombreArchivoDescarga;
            descarga.Should().EndWith($"_v{respaldo.VersionDelDia}.pdf", "el selector y la descarga numeran igual");
        }
    }

    [Fact]
    public async Task Un_Documento_sin_archivo_no_sale_ni_vale_como_respaldo_para_los_Commands()
    {
        // D-23 pide un respaldo que acredite la autorización: un registro sin archivo no la acredita.
        var conArchivo = Documento.DeEmpresa(_cliente, _acta.Id, new DateOnly(2026, 11, 1), VigenciaDocumento.NoCaduca, "acta.pdf");
        var sinArchivo = Documento.DeEmpresa(_cliente, _acta.Id, new DateOnly(2026, 11, 5), VigenciaDocumento.NoCaduca);
        _documentos.ListaDocumentos.AddRange([conArchivo, sinArchivo]);
        sinArchivo.ArchivoUrl.Should().BeNull("precondición: el alta admite un Documento sin archivo");

        var respaldos = await Leer();

        respaldos!.Select(r => r.DocumentoId).Should().Equal(conArchivo.Id);
        (await RespaldoNoAplica.ValidoAsync(sinArchivo.Id, _cliente, _documentos, CancellationToken.None)).Should().BeFalse();
        (await RespaldoNoAplica.ValidoAsync(conArchivo.Id, _cliente, _documentos, CancellationToken.None)).Should().BeTrue("control");
    }

    [Theory]
    [InlineData("Cancelado")]
    [InlineData("Finalizado")]
    [InlineData("Rechazado")]
    [InlineData("SuspendidoConCierre")]
    public async Task Con_el_contrato_cerrado_responde_nulo_como_los_Commands(string cierre)
    {
        var contrato = ContratoAcceso.Crear(_cliente, Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null,
            pendienteDeConfirmar: cierre == "Rechazado");
        _contratos.ListaContratos.Add(contrato);
        _documentos.ListaDocumentos.Add(Documento.DeEmpresa(_cliente, _acta.Id, new DateOnly(2026, 11, 1), VigenciaDocumento.NoCaduca, "acta.pdf"));
        (await Leer(contratoId: contrato.Id)).Should().ContainSingle("control: con el contrato abierto se lista");

        switch (cierre)
        {
            case "Cancelado": contrato.Cancelar(new DateOnly(2025, 12, 1), tieneActividad: false); break;
            case "Finalizado": contrato.Finalizar(new DateOnly(2026, 6, 30), new DateOnly(2026, 6, 30)); break;
            case "Rechazado": contrato.RechazarPorTenantContratista(); break;
            default:
                // Un Suspendido finalizado conserva la columna en Suspendido: solo el estado efectivo dice que está cerrado.
                contrato.Suspender();
                contrato.Finalizar(new DateOnly(2026, 6, 30), new DateOnly(2026, 6, 30));
                contrato.Estado.Should().Be(EstadoContratoAcceso.Suspendido);
                break;
        }

        contrato.EstadoEfectivo.Should().BeOneOf(EstadoContratoAcceso.Finalizado, EstadoContratoAcceso.Cancelado, EstadoContratoAcceso.Rechazado);
        (await Leer(contratoId: contrato.Id)).Should().BeNull("Marcar y Editar responden ContratoCerrado: no se ofrece nada que elegir");
    }

    [Fact]
    public async Task No_salen_los_de_un_Trabajador_un_vehiculo_un_Proyecto_otra_Empresa_ni_los_sustituidos_o_eliminados()
    {
        var valido = Documento.DeEmpresa(_cliente, _acta.Id, new DateOnly(2026, 11, 1), VigenciaDocumento.NoCaduca, "valido.pdf");
        var sustituido = Documento.DeEmpresa(_cliente, _poliza.Id, new DateOnly(2026, 9, 1), VigenciaDocumento.NoCaduca, "v1.pdf");
        var sustituto = Documento.DeEmpresa(_cliente, _poliza.Id, new DateOnly(2026, 11, 2), VigenciaDocumento.NoCaduca, "v2.pdf");
        sustituido.SustituirPor(sustituto, MotivoSustitucionDocumento.SubidaNueva, new DateTime(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc));
        var eliminado = Documento.DeCliente(_cliente, _acta.Id, new DateOnly(2026, 11, 3), VigenciaDocumento.NoCaduca, "borrado.pdf");
        eliminado.MarcarComoEliminado(_usuario);
        _documentos.ListaDocumentos.AddRange([
            valido, sustituido, sustituto, eliminado,
            Documento.DeTrabajador(Guid.NewGuid(), _acta.Id, new DateOnly(2026, 11, 4), VigenciaDocumento.NoCaduca),
            Documento.DeVehiculo(Guid.NewGuid(), _acta.Id, new DateOnly(2026, 11, 4), VigenciaDocumento.NoCaduca),
            Documento.DeProyecto(Guid.NewGuid(), _acta.Id, new DateOnly(2026, 11, 4), VigenciaDocumento.NoCaduca),
            Documento.DeEmpresa(Guid.NewGuid(), _acta.Id, new DateOnly(2026, 11, 4), VigenciaDocumento.NoCaduca, "otra.pdf"),
            Documento.DeCliente(Guid.NewGuid(), _acta.Id, new DateOnly(2026, 11, 4), VigenciaDocumento.NoCaduca, "otro.pdf")]);

        var respaldos = await Leer();

        respaldos!.Select(r => r.DocumentoId).Should().BeEquivalentTo(new[] { valido.Id, sustituto.Id });
    }

    [Fact]
    public async Task Cada_respaldo_que_lista_es_uno_que_Marcar_acepta_y_uno_que_no_lista_Marcar_lo_rechaza()
    {
        // Paridad con los Commands: la consulta es una sola definición (RespaldoNoAplica.Candidatos), esto lo comprueba desde fuera.
        var listado = Documento.DeEmpresa(_cliente, _acta.Id, new DateOnly(2026, 11, 1), VigenciaDocumento.NoCaduca, "acta.pdf");
        var ajeno = Documento.DeEmpresa(Guid.NewGuid(), _acta.Id, new DateOnly(2026, 11, 1), VigenciaDocumento.NoCaduca, "ajeno.pdf");
        _documentos.ListaDocumentos.AddRange([listado, ajeno]);

        var respaldos = await Leer();

        respaldos!.Select(r => r.DocumentoId).Should().Equal(listado.Id);
        (await RespaldoNoAplica.ValidoAsync(listado.Id, _cliente, _documentos, CancellationToken.None)).Should().BeTrue();
        (await RespaldoNoAplica.ValidoAsync(ajeno.Id, _cliente, _documentos, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task Sin_ningun_Documento_elegible_responde_una_lista_vacia_y_no_nulo()
    {
        (await Leer()).Should().NotBeNull().And.BeEmpty();
    }

    // ── Autoridad, alcance y Tenant ──────────────────────────────────────────────────

    [Fact]
    public async Task Sin_el_Cliente_empresarial_del_contrato_en_cartera_responde_nulo_aunque_tenga_Documentos()
    {
        _documentos.ListaDocumentos.Add(Documento.DeEmpresa(_cliente, _acta.Id, new DateOnly(2026, 11, 1), VigenciaDocumento.NoCaduca, "acta.pdf"));

        (await Leer(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid()]))).Should().BeNull();
        (await Leer(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente])))
            .Should().ContainSingle("control: con su Cliente empresarial en cartera se lista");
    }

    [Fact]
    public async Task Un_usuario_de_portal_recibe_nulo()
    {
        _documentos.ListaDocumentos.Add(Documento.DeEmpresa(_cliente, _acta.Id, new DateOnly(2026, 11, 1), VigenciaDocumento.NoCaduca, "acta.pdf"));

        (await Leer(new AlcanceDatosServiceFalso(ladoDeGestion: false))).Should().BeNull();
    }

    [Fact]
    public async Task Quien_solo_puede_leer_y_no_gestionar_recibe_nulo()
    {
        _documentos.ListaDocumentos.Add(Documento.DeEmpresa(_cliente, _acta.Id, new DateOnly(2026, 11, 1), VigenciaDocumento.NoCaduca, "acta.pdf"));

        (await Leer(autorizacion: new AutorizacionInboundSoloCon(CapacidadInbound.LeerInbound))).Should().BeNull();
        (await Leer(autorizacion: new AutorizacionInboundSoloCon(CapacidadInbound.GestionarInbound)))
            .Should().ContainSingle("control: con la capacidad de gestionar se lista");
    }

    [Fact]
    public async Task Un_contrato_que_la_sesion_no_ve_responde_nulo()
    {
        // Un contrato que no está en el contexto de la sesión (no existe o lo esconden el filtro global de Tenant y la RLS) responde
        // nulo, igual que uno fuera de cartera. El aislamiento entre Tenants en sí no se observa aquí: lo prueban Infrastructure y la
        // suite de integración con PostgreSQL.
        (await Leer(contratoId: Guid.NewGuid())).Should().BeNull();
        (await Leer()).Should().NotBeNull("control: el contrato del Tenant de la sesión sí se lee");
    }

    // ── Apoyo ────────────────────────────────────────────────────────────────────────

    private Task<IReadOnlyList<RespaldoNoAplicaDto>?> Leer(
        AlcanceDatosServiceFalso? alcance = null, Guid? contratoId = null, IAutorizacionInbound? autorizacion = null) =>
        new ObtenerRespaldosNoAplicaContratoQueryHandler(
                _contratos, _documentos, _tipos, alcance ?? new AlcanceDatosServiceFalso(), autorizacion ?? new AutorizacionInboundQuePermite())
            .Handle(new ObtenerRespaldosNoAplicaContratoQuery(contratoId ?? _contrato.Id), CancellationToken.None);

    private sealed class AutorizacionInboundSoloCon(CapacidadInbound concedida) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(capacidad == concedida);
    }
}
