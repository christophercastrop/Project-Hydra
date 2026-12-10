using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentoPorId;
using CaeManager.Application.Documentos.Queries.ObtenerFichaDocumento360;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Domain.Configuracion;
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
    public async Task La_version_de_cada_respaldo_es_la_de_la_pestana_Versiones_del_Documento_360_y_no_la_del_nombre_de_archivo()
    {
        // Misma emisión y mismo Cliente empresarial: una «Poliza» (otro tipo, que la descarga agrupa con «Póliza» por su nombre
        // de archivo) y tres «Póliza», la primera sustituida por la segunda. La pestaña Versiones agrupa por tipo: las «Póliza»
        // elegibles son la 2 y la 3 (cuenta la sustituida y no la «Poliza»), y la «Poliza» es la 1 de su tipo.
        var polizaSinTilde = new TipoDocumento(
            "Poliza de responsabilidad civil", 12, aplicaVencimientoAutomatico: true, orden: 3, AmbitoAplicacion.Empresa);
        _tipos.ListaTiposDocumento.Add(polizaSinTilde);
        var empresa = new CaeManager.Domain.Empresas.Empresa("Cliente Norte S.L.", "B10380186");
        var contrato = ContratoAcceso.Crear(empresa.Id, Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
        _contratos.ListaContratos.Add(contrato);
        var emision = new DateOnly(2026, 11, 2);
        var otraTilde = Documento.DeEmpresa(empresa.Id, polizaSinTilde.Id, emision, VigenciaDocumento.NoCaduca, "poliza-0.pdf");
        var v1 = Documento.DeEmpresa(empresa.Id, _poliza.Id, emision, VigenciaDocumento.NoCaduca, "poliza-1.pdf");
        var v2 = Documento.DeEmpresa(empresa.Id, _poliza.Id, emision, VigenciaDocumento.NoCaduca, "poliza-2.pdf");
        var v3 = Documento.DeEmpresa(empresa.Id, _poliza.Id, emision, VigenciaDocumento.NoCaduca, "poliza-3.pdf");
        var alta = typeof(EntidadBase).GetProperty(nameof(EntidadBase.CreadoEnUtc))!;
        alta.SetValue(otraTilde, new DateTime(2026, 11, 2, 7, 0, 0, DateTimeKind.Utc));
        alta.SetValue(v1, new DateTime(2026, 11, 2, 8, 0, 0, DateTimeKind.Utc));
        alta.SetValue(v2, new DateTime(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc));
        alta.SetValue(v3, new DateTime(2026, 11, 3, 9, 0, 0, DateTimeKind.Utc));
        v1.SustituirPor(v2, MotivoSustitucionDocumento.SubidaNueva, new DateTime(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc));
        _documentos.ListaDocumentos.AddRange([v3, v1, otraTilde, v2]);

        var respaldos = await Leer(contratoId: contrato.Id);

        respaldos!.Select(r => (r.DocumentoId, r.VersionDelDia)).Should().BeEquivalentTo(new[] { (otraTilde.Id, 1), (v2.Id, 2), (v3.Id, 3) });

        // La pestaña Versiones del Documento 360, leída desde la versión sustituida del grupo de «Póliza».
        var empresas = new EmpresasQueryContextFalso();
        empresas.ListaEmpresas.Add(empresa);
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: true);
        var cabecera = new ObtenerDocumentoPorIdQueryHandler(_documentos, empresas, null!, _tipos, null!, null!, alcance);
        var detalle = await cabecera.Handle(new ObtenerDocumentoPorIdQuery(v1.Id), CancellationToken.None);
        var configuracion = new ConfiguracionQueryContextFalso();
        configuracion.ListaParametrosSistema.Add(new ParametroSistema(30, 7));
        var ficha = await new ObtenerFichaDocumento360QueryHandler(
                new MediatorFalso { Respuesta = detalle }, _documentos, _tipos, null!, null!, null!, empresas, null!, configuracion,
                null!, alcance)
            .Handle(new ObtenerFichaDocumento360Query(v1.Id), CancellationToken.None);
        var pestana = ficha!.Versiones.ToDictionary(v => v.Id, v => v.NombreArchivo);
        pestana[v2.Id].Should().EndWith("_v2.pdf", "el selector dice «versión 2» y la pestaña, _v2");
        pestana[v3.Id].Should().EndWith("_v3.pdf", "el selector dice «versión 3» y la pestaña, _v3");
        pestana.Should().NotContainKey(otraTilde.Id, "la «Poliza» es de otro tipo y la pestaña no la cuenta");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Un_Documento_sin_archivo_no_sale_ni_vale_como_respaldo_para_los_Commands(string? referencia)
    {
        // D-23 pide un respaldo que acredite la autorización: un registro sin archivo (referencia nula, vacía o de solo
        // espacios) no la acredita. Desde que el alta normaliza a nulo toda referencia de solo espacios, las filas con una
        // referencia vacía o de espacios son datos anteriores a esa normalización (no se saneó ninguna): se materializan
        // aquí como las materializa EF, fijando la propiedad sin pasar por las factorías.
        var conArchivo = Documento.DeEmpresa(_cliente, _acta.Id, new DateOnly(2026, 11, 1), VigenciaDocumento.NoCaduca, "acta.pdf");
        var sinArchivo = Documento.DeEmpresa(_cliente, _acta.Id, new DateOnly(2026, 11, 5), VigenciaDocumento.NoCaduca, "temporal.pdf");
        typeof(Documento).GetProperty(nameof(Documento.ArchivoUrl))!.SetValue(sinArchivo, referencia);
        _documentos.ListaDocumentos.AddRange([conArchivo, sinArchivo]);
        sinArchivo.ArchivoUrl.Should().Be(referencia, "precondición: la fila materializada conserva la referencia de solo espacios");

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
