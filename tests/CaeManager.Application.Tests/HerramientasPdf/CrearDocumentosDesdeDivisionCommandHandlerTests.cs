using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Commands.CrearDocumento;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using FluentAssertions;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Application.Tests.HerramientasPdf;

public class CrearDocumentosDesdeDivisionCommandHandlerTests
{
    private static readonly DateOnly Emision = new(2026, 1, 15);

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _empresaId = Guid.NewGuid();
    private readonly Guid _subcontrataId = Guid.NewGuid();
    private readonly Guid _trabajadorId = Guid.NewGuid();
    private readonly Guid _vehiculoId = Guid.NewGuid();
    private readonly Guid _tipoId = Guid.NewGuid();
    private readonly MediatorDeDivision _mediator = new();
    private readonly AlmacenEnMemoria _almacen = new();
    private readonly DivisorFalso _divisor = new();
    private readonly RegistroQueCapturaTodo<CrearDocumentosDesdeDivisionCommandHandler> _registro = new();

    private CrearDocumentosDesdeDivisionCommandHandler Handler(
        Guid? tenant = null, bool disponible = true, AlcanceDatosServiceFalso? alcance = null, ITenantActual? tenantActual = null)
    {
        var tenantDelHandler = tenantActual ?? new TenantFijo(tenant ?? _tenantId);
        _almacen.Tenant = tenantDelHandler;
        _mediator.Catalogo = Result.Exito(new CatalogoDivisionPdf(
            new EmpresaDivisionPdf(_empresaId, "Montajes Norte S.L.", "B12345678"),
            [new EmpresaDivisionPdf(_subcontrataId, "Pintura Sur S.L.", null)],
            [new TrabajadorDivisionPdf(_trabajadorId, "Ana", "Pérez", null, _subcontrataId)],
            [new VehiculoDivisionPdf(_vehiculoId, "Furgoneta", "1234 KLM", _empresaId)],
            [new TipoDocumentoDivisionPdf(_tipoId, "Certificado", AmbitoAplicacion.Empresa, false, null, [])]));

        return new CrearDocumentosDesdeDivisionCommandHandler(
            new Disponibilidad(disponible), tenantDelHandler, _mediator, _divisor, _almacen,
            alcance ?? new AlcanceDatosServiceFalso(), _registro);
    }

    private CrearDocumentosDesdeDivisionCommand Comando(params TramoACrear[] tramos) =>
        new([1, 2, 3], "paquete.pdf", _tenantId, _empresaId, tramos);

    private TramoACrear Tramo(int inicial, int final, ClaseTitular clase, Guid titular) =>
        new(inicial, final, clase, titular, _tipoId, Emision, null, false);

    [Fact]
    public async Task Una_Empresa_gestionada_fuera_de_la_cartera_no_crea_nada()
    {
        var resultado = await Handler(alcance: new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsParaGestion: []))
            .Handle(Comando(Tramo(1, 1, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ObtenerCatalogoDivisionPdfQueryHandler.ErrorEmpresaNoGestionable);
        _mediator.Altas.Should().BeEmpty();
        _almacen.Guardados.Should().BeEmpty();
    }
    [Fact]
    public async Task La_confirmacion_de_general_no_se_propaga_a_los_demas_tramos()
    {
        var resultado = await Handler().Handle(Comando(
            Tramo(1, 2, ClaseTitular.EmpresaGestionada, _empresaId) with { GeneralConfirmado = true },
            Tramo(3, 3, ClaseTitular.Subcontrata, _subcontrataId)), default);
        resultado.EsExitoso.Should().BeTrue();
        _mediator.Altas.Select(a => a.GeneralConfirmado).Should().Equal(true, false);
    }

    [Fact]
    public async Task Cada_tramo_pasa_por_el_alta_normal_con_su_propietario_y_su_archivo()
    {
        var resultado = await Handler().Handle(Comando(
            Tramo(1, 2, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(3, 3, ClaseTitular.Subcontrata, _subcontrataId),
            Tramo(4, 4, ClaseTitular.Trabajador, _trabajadorId),
            Tramo(5, 6, ClaseTitular.Vehiculo, _vehiculoId)), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().OnlyContain(r => r.Estado == EstadoTramoCreado.Creado && r.DocumentoId != null);

        var altas = _mediator.Altas;
        altas.Select(a => (a.EmpresaId, a.TrabajadorId, a.VehiculoId)).Should().Equal(
            (_empresaId, (Guid?)null, (Guid?)null),
            (_subcontrataId, null, null),
            (null, _trabajadorId, null),
            (null, null, _vehiculoId));
        altas.Should().OnlyContain(a => a.ClienteId == null && a.ProyectoId == null && a.TipoDocumentoId == _tipoId && a.FechaEmision == Emision);
        altas.Select(a => a.ArchivoUrl).Should().Equal(_almacen.Guardados.Keys);
        altas[0].Comentarios.Should().Be("Creado con Dividir: páginas 1-2 del PDF original.");
        _divisor.Extraidos.Should().Equal((1, 2), (3, 3), (4, 4), (5, 6));
    }

    [Fact]
    public async Task Sin_turno_en_el_proceso_aparte_a_mitad_del_lote_no_se_pierde_lo_ya_creado()
    {
        // El proceso aparte no consta terminado al extraer el segundo tramo: lanzar perdería el Documento ya creado.
        _divisor.LanzarAlExtraer = (3, new EntradaPdfRetenidaException());

        var resultado = await Handler().Handle(Comando(
            Tramo(1, 2, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(3, 3, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(4, 4, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        resultado.Valor.Select(r => r.Estado).Should().Equal(
            EstadoTramoCreado.Creado, EstadoTramoCreado.Rechazado, EstadoTramoCreado.Rechazado);
        _divisor.Extraidos.Should().Equal([(1, 2)], "tras cortarse el lote no se pide ningún tramo más");
        resultado.Valor.Select(r => r.EntradaRetenida).Should().Equal([false, true, true],
            "la pantalla tiene que saber que el proceso aparte no consta terminado para retener la reserva del original");
    }

    [Fact]
    public async Task Sin_turno_a_mitad_del_lote_se_corta_sin_marcar_la_entrada_retenida()
    {
        // Falta de turno pasajera: ningún hijo quedó vivo, así que la pantalla sí devuelve la reserva del original.
        _divisor.LanzarAlExtraer = (3, new PresupuestoMemoriaAgotadoException());

        var resultado = await Handler().Handle(Comando(
            Tramo(1, 2, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(3, 3, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(4, 4, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        resultado.Valor.Select(r => r.Estado).Should().Equal(
            EstadoTramoCreado.Creado, EstadoTramoCreado.Rechazado, EstadoTramoCreado.Rechazado);
        resultado.Valor.Should().NotContain(r => r.EntradaRetenida,
            "retener sin un hijo vivo dejaría la reserva del original fuera del presupuesto hasta reiniciar la instancia");
    }

    [Fact]
    public async Task Sin_turno_tras_tramos_que_no_crearon_nada_lanza_para_que_la_pantalla_conserve_el_original()
    {
        // El primer tramo sale demasiado grande y no crea nada: tragar la excepción daría por terminado un lote sin
        // ningún Documento, y la pantalla retiraría el original por un fallo pasajero.
        _divisor.PaginaEnorme = 1;
        _divisor.LanzarAlExtraer = (3, new PresupuestoMemoriaAgotadoException());

        var crear = () => Handler().Handle(Comando(
            Tramo(1, 2, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(3, 3, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        await crear.Should().ThrowAsync<PresupuestoMemoriaAgotadoException>();
        _mediator.Altas.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_turno_en_el_proceso_aparte_antes_del_primer_tramo_lanza_para_que_la_pantalla_avise()
    {
        _divisor.LanzarAlExtraer = (1, new PresupuestoMemoriaAgotadoException());

        var crear = () => Handler().Handle(Comando(Tramo(1, 2, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        await crear.Should().ThrowAsync<PresupuestoMemoriaAgotadoException>();
    }

    [Fact]
    public async Task Si_el_selector_cambio_de_Tenant_se_rechaza_sin_leer_ni_crear_nada()
    {
        var resultado = await Handler(tenant: Guid.NewGuid()).Handle(
            Comando(Tramo(1, 1, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(CrearDocumentosDesdeDivisionCommandHandler.ErrorTenantCruzado);
        _mediator.Altas.Should().BeEmpty();
        _almacen.Guardados.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_el_Tenant_activo_cambia_durante_una_extraccion_ese_tramo_no_se_guarda_bajo_el_otro_y_se_conserva_lo_creado()
    {
        // ALTO de la ronda 4: el almacenamiento cifra con el Tenant activo. Si el selector pasa de A a B mientras se espera
        // al proceso aparte, el tramo de A no puede escribirse bajo B.
        var tenant = new TenantCambiante(_tenantId);
        var otro = Guid.NewGuid();
        _divisor.DuranteLaExtraccion = pagina => { if (pagina == 3) tenant.TenantId = otro; };

        var resultado = await Handler(tenantActual: tenant).Handle(Comando(
            Tramo(1, 2, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(3, 3, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(4, 4, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        resultado.Valor.Select(r => r.Estado).Should().Equal(
            EstadoTramoCreado.Creado, EstadoTramoCreado.Rechazado, EstadoTramoCreado.Rechazado);
        _almacen.TenantDeCadaGuardado.Values.Should().Equal([_tenantId], "nada se escribe con el Tenant que no es el del asistente");
        _mediator.Altas.Should().ContainSingle();
        _divisor.Extraidos.Should().Equal([(1, 2), (3, 3)], "tras el cambio de Tenant no se pide ningún tramo más");
    }

    [Fact]
    public async Task Si_el_Tenant_activo_cambia_durante_la_primera_extraccion_falla_como_al_empezar_sin_guardar_nada()
    {
        var tenant = new TenantCambiante(_tenantId);
        _divisor.DuranteLaExtraccion = _ => tenant.TenantId = Guid.NewGuid();

        var resultado = await Handler(tenantActual: tenant).Handle(Comando(
            Tramo(1, 2, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(3, 3, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(CrearDocumentosDesdeDivisionCommandHandler.ErrorTenantCruzado);
        _almacen.Guardados.Should().BeEmpty();
        _mediator.Altas.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_el_Tenant_activo_cambia_durante_el_guardado_no_se_da_de_alta_y_se_intenta_retirar_con_el_Tenant_activo()
    {
        var tenant = new TenantCambiante(_tenantId);
        var otro = Guid.NewGuid();
        _almacen.DuranteElGuardado = archivo => { if (archivo == "paquete-pag-3-3.pdf") tenant.TenantId = otro; };

        var resultado = await Handler(tenantActual: tenant).Handle(Comando(
            Tramo(1, 2, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(3, 3, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(4, 4, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        resultado.Valor.Select(r => r.Estado).Should().Equal(
            EstadoTramoCreado.Creado, EstadoTramoCreado.Rechazado, EstadoTramoCreado.Rechazado);
        _mediator.Altas.Should().ContainSingle("el alta también sellaría con el Tenant activo");
        _almacen.Eliminaciones.Should().Equal([("paquete-pag-3-3.pdf", (Guid?)otro)],
            "si el archivo se hubiera escrito bajo el Tenant activo, solo con él se encuentra para retirarlo");
    }

    [Fact]
    public async Task Si_el_Tenant_activo_cambia_durante_un_alta_rechazada_no_se_intenta_retirar_su_archivo_con_el_otro()
    {
        var tenant = new TenantCambiante(_tenantId);
        _mediator.RechazarAlta = n => n == 2 ? Error.Crear("Documento.Fallo", "Rechazado por el alta") : null;
        _mediator.DuranteElAlta = intento => { if (intento == 2) tenant.TenantId = Guid.NewGuid(); };

        var resultado = await Handler(tenantActual: tenant).Handle(Comando(
            Tramo(1, 1, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(2, 2, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(3, 3, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        resultado.Valor.Select(r => r.Estado).Should().Equal(
            EstadoTramoCreado.Creado, EstadoTramoCreado.Rechazado, EstadoTramoCreado.Rechazado);
        _almacen.Eliminaciones.Should().BeEmpty("el archivo se escribió bajo el Tenant del asistente: con otro no se encuentra");
        _almacen.TenantDeCadaGuardado.Values.Should().OnlyContain(t => t == _tenantId);
        _divisor.Extraidos.Should().Equal([(1, 1), (2, 2)],
            "con otro Tenant activo no se ocupa el turno del proceso aparte para un tramo que no se va a guardar");
    }

    [Fact]
    public async Task Si_no_se_puede_usar_el_proceso_aparte_el_lote_se_corta_sin_lanzar_mas_y_conserva_lo_creado()
    {
        // Lo que lanza la extracción (arrancar el proceso aparte, sus tuberías) es de la instancia, no del PDF.
        _divisor.LanzarAlExtraer = (3, new IOException("tubería rota"));

        var resultado = await Handler().Handle(Comando(
            Tramo(1, 2, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(3, 3, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(4, 4, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        resultado.Valor.Select(r => r.Estado).Should().Equal(
            EstadoTramoCreado.Creado, EstadoTramoCreado.Rechazado, EstadoTramoCreado.Rechazado);
        _divisor.Extraidos.Should().Equal([(1, 2)], "tras el fallo de la instancia no se intenta lanzar ninguno más");
        resultado.Valor[2].Detalle.Should().Contain("fallo interno");
    }

    [Fact]
    public async Task Un_PDF_que_agota_el_proceso_aparte_corta_el_lote_sin_lanzar_mas_procesos_y_conserva_lo_creado()
    {
        // MEDIO de la ronda 4: cada tramo lanza un proceso aparte con el turno compartido con Unir.
        _divisor.PaginaDemasiadoCompleja = 3;

        var resultado = await Handler().Handle(Comando(
            Tramo(1, 2, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(3, 3, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(4, 4, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(5, 6, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        resultado.Valor.Select(r => r.Estado).Should().Equal(
            EstadoTramoCreado.Creado, EstadoTramoCreado.Rechazado, EstadoTramoCreado.Rechazado, EstadoTramoCreado.Rechazado);
        _divisor.Extraidos.Should().Equal([(1, 2), (3, 3)], "con el PDF que agota el proceso aparte no se lanza ninguno más");
        _mediator.Altas.Should().ContainSingle();
    }

    [Fact]
    public async Task Un_PDF_que_agota_el_proceso_aparte_en_el_primer_tramo_devuelve_todos_rechazados_sin_seguir()
    {
        _divisor.PaginaDemasiadoCompleja = 1;

        var resultado = await Handler().Handle(Comando(
            Tramo(1, 2, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(3, 3, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        resultado.Valor.Should().OnlyContain(r => r.Estado == EstadoTramoCreado.Rechazado);
        _divisor.Extraidos.Should().Equal([(1, 2)]);
    }

    [Fact]
    public async Task Cancelar_durante_la_espera_del_proceso_aparte_devuelve_lo_ya_creado()
    {
        // MEDIO de la ronda 4: lanzar perdería la lista y un reintento duplicaría el Documento ya creado.
        _divisor.LanzarAlExtraer = (3, new OperationCanceledException());

        var resultado = await Handler().Handle(Comando(
            Tramo(1, 2, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(3, 3, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(4, 4, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        resultado.Valor.Select(r => r.Estado).Should().Equal(
            EstadoTramoCreado.Creado, EstadoTramoCreado.Rechazado, EstadoTramoCreado.Rechazado);
        _divisor.Extraidos.Should().Equal([(1, 2)]);
    }

    [Fact]
    public async Task Cancelar_antes_de_crear_ningun_Documento_lanza()
    {
        _divisor.LanzarAlExtraer = (1, new OperationCanceledException());

        var crear = () => Handler().Handle(Comando(Tramo(1, 2, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        await crear.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Cancelar_a_mitad_de_un_alta_la_da_por_pendiente_de_comprobar_y_conserva_su_archivo()
    {
        _mediator.LanzarEnAlta = n => n == 1 ? new OperationCanceledException() : null;

        var resultado = await Handler().Handle(
            Comando(Tramo(1, 2, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        resultado.Valor.Single().Estado.Should().Be(EstadoTramoCreado.SinConfirmar);
        _almacen.Guardados.Should().ContainSingle("el Documento pudo quedar guardado antes de la cancelación");
    }

    [Fact]
    public async Task Cancelado_entre_el_guardado_y_el_alta_retira_el_archivo_y_devuelve_lo_creado()
    {
        using var cancelacion = new CancellationTokenSource();
        _almacen.DuranteElGuardado = archivo => { if (archivo == "paquete-pag-3-3.pdf") cancelacion.Cancel(); };

        var resultado = await Handler().Handle(Comando(
            Tramo(1, 2, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(3, 3, ClaseTitular.EmpresaGestionada, _empresaId)), cancelacion.Token);

        resultado.Valor.Select(r => r.Estado).Should().Equal(EstadoTramoCreado.Creado, EstadoTramoCreado.Rechazado);
        _mediator.Altas.Should().ContainSingle();
        _almacen.Guardados.Keys.Should().Equal(["paquete-pag-1-2.pdf"], "el alta no llegó a empezar: el archivo no tiene Documento");
    }

    [Fact]
    public async Task Sin_Tenant_resuelto_falla_cerrado()
    {
        var handler = new CrearDocumentosDesdeDivisionCommandHandler(
            new Disponibilidad(true), new TenantFijo(null), _mediator, _divisor, _almacen,
            new AlcanceDatosServiceFalso(),
            NullLogger<CrearDocumentosDesdeDivisionCommandHandler>.Instance);

        var resultado = await handler.Handle(Comando(Tramo(1, 1, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(CrearDocumentosDesdeDivisionCommandHandler.ErrorTenantCruzado);
    }

    [Fact]
    public async Task Una_Empresa_gestionada_fuera_de_la_cartera_se_rechaza_con_el_error_del_catalogo()
    {
        var handler = Handler();
        _mediator.Catalogo = Result.Fallo<CatalogoDivisionPdf>(
            Error.Crear(ObtenerCatalogoDivisionPdfQueryHandler.ErrorEmpresaNoGestionable, "fuera"));

        var resultado = await handler.Handle(Comando(Tramo(1, 1, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ObtenerCatalogoDivisionPdfQueryHandler.ErrorEmpresaNoGestionable);
        _almacen.Guardados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(ClaseTitular.EmpresaGestionada)]
    [InlineData(ClaseTitular.Subcontrata)]
    [InlineData(ClaseTitular.Trabajador)]
    [InlineData(ClaseTitular.Vehiculo)]
    public async Task Un_titular_ajeno_rechaza_la_peticion_entera_antes_de_crear_nada(ClaseTitular clase)
    {
        var resultado = await Handler().Handle(Comando(
            Tramo(1, 1, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(2, 2, clase, Guid.NewGuid())), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(CrearDocumentosDesdeDivisionCommandHandler.ErrorTitularAjeno);
        _mediator.Altas.Should().BeEmpty();
        _almacen.Guardados.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_Trabajador_declarado_como_Vehiculo_no_cuela_por_tener_un_id_conocido()
    {
        var resultado = await Handler().Handle(
            Comando(Tramo(1, 1, ClaseTitular.Vehiculo, _trabajadorId)), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(CrearDocumentosDesdeDivisionCommandHandler.ErrorTitularAjeno);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(3, 2)]
    [InlineData(10, 11)]
    public async Task Paginas_fuera_del_PDF_no_se_crean(int inicial, int final)
    {
        var resultado = await Handler().Handle(
            Comando(Tramo(inicial, final, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(CrearDocumentosDesdeDivisionCommandHandler.ErrorTramosInvalidos);
    }

    [Fact]
    public async Task Dos_tramos_solapados_no_se_crean()
    {
        var resultado = await Handler().Handle(Comando(
            Tramo(1, 3, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(3, 4, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(CrearDocumentosDesdeDivisionCommandHandler.ErrorTramosInvalidos);
        _mediator.Altas.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_tramo_de_mas_de_10_MB_avisa_y_no_se_crea_pero_los_demas_si()
    {
        _divisor.PaginaEnorme = 2;

        var resultado = await Handler().Handle(Comando(
            Tramo(1, 1, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(2, 2, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(3, 3, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        resultado.Valor.Select(r => r.Estado).Should().Equal(
            EstadoTramoCreado.Creado, EstadoTramoCreado.DemasiadoGrande, EstadoTramoCreado.Creado);
        _mediator.Altas.Should().HaveCount(2);
        _almacen.Guardados.Should().HaveCount(2, "el tramo que no se crea tampoco se guarda");
    }

    [Fact]
    public async Task Guardar_extrae_cada_tramo_con_la_cota_del_alta_y_el_que_la_pasa_al_escribirse_avisa_de_tamano()
    {
        _divisor.PaginaEnorme = 2;
        _divisor.RespetaCota = true;

        var resultado = await Handler().Handle(Comando(
            Tramo(1, 1, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(2, 2, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        _divisor.Cotas.Should().Equal([LimitesArchivoSubido.TamanoMaximoBytes, LimitesArchivoSubido.TamanoMaximoBytes],
            "el tramo se corta mientras se escribe, sin ocupar más de lo que cabe en un Documento");
        resultado.Valor.Select(r => r.Estado).Should().Equal(EstadoTramoCreado.Creado, EstadoTramoCreado.DemasiadoGrande);
        _almacen.Guardados.Should().HaveCount(1);
    }

    [Fact]
    public async Task Exactamente_10_MB_si_se_crea()
    {
        _divisor.PaginaEnorme = 1;
        _divisor.TamanoEnorme = LimitesArchivoSubido.TamanoMaximoBytes;

        var resultado = await Handler().Handle(
            Comando(Tramo(1, 1, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        resultado.Valor.Single().Estado.Should().Be(EstadoTramoCreado.Creado);
    }

    [Fact]
    public async Task Un_tramo_que_el_alta_rechaza_retira_su_archivo_y_no_deshace_los_anteriores()
    {
        _mediator.RechazarAlta = n => n == 2 ? Error.Crear("Documento.Fallo", "Rechazado por el alta") : null;

        var resultado = await Handler().Handle(Comando(
            Tramo(1, 1, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(2, 2, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        resultado.Valor.Select(r => r.Estado).Should().Equal(EstadoTramoCreado.Creado, EstadoTramoCreado.Rechazado);
        resultado.Valor[1].Detalle.Should().Be("Rechazado por el alta");
        _almacen.Guardados.Should().HaveCount(1, "el archivo del tramo rechazado no se queda huérfano");
    }

    [Fact]
    public async Task El_fallo_al_retirar_el_archivo_de_un_tramo_rechazado_se_registra_sin_datos_personales()
    {
        _mediator.RechazarAlta = _ => Error.Crear("Documento.DestinoInvalido", "Rechazado por el alta");
        _almacen.FalloAlEliminar = new IOException("persona@ejemplo.test");

        var resultado = await Handler().Handle(Comando(Tramo(1, 1, ClaseTitular.EmpresaGestionada, _empresaId)),
            CancellationToken.None);

        resultado.Valor.Should().ContainSingle().Which.Estado.Should().Be(EstadoTramoCreado.Rechazado);
        _almacen.Eliminaciones.Should().ContainSingle();
        _registro.DebeRegistrarDiagnostico("No se pudo retirar el archivo de un tramo de Dividir", nameof(IOException));
        _registro.DebeEstarLimpioDeDatosPersonales("paquete-pag-1-1.pdf");
    }

    [Fact]
    public async Task Una_excepcion_del_alta_conserva_el_archivo_y_no_pierde_lo_ya_creado()
    {
        _mediator.LanzarEnAlta = n => n == 2 ? new InvalidOperationException("fallo tras guardar") : null;

        var resultado = await Handler().Handle(Comando(
            Tramo(1, 1, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(2, 2, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(3, 3, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        resultado.Valor.Select(r => r.Estado).Should().Equal(
            EstadoTramoCreado.Creado, EstadoTramoCreado.SinConfirmar, EstadoTramoCreado.Creado);
        _almacen.Guardados.Should().HaveCount(3, "el Documento pudo guardarse antes del fallo y necesita su archivo");
    }

    [Fact]
    public async Task Una_validacion_del_alta_retira_el_archivo_y_rechaza_solo_ese_tramo()
    {
        _mediator.LanzarEnAlta = n => n == 1
            ? new ValidationException([new ValidationFailure("FechaEmision", "No válida")])
            : null;

        var resultado = await Handler().Handle(
            Comando(Tramo(1, 1, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        resultado.Valor.Single().Estado.Should().Be(EstadoTramoCreado.Rechazado);
        resultado.Valor.Single().Detalle.Should().Be("No válida");
        _almacen.Guardados.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_fallo_al_guardar_un_tramo_no_pierde_lo_ya_creado()
    {
        _almacen.FallarEn = "paquete-pag-2-2.pdf";

        var resultado = await Handler().Handle(Comando(
            Tramo(1, 1, ClaseTitular.EmpresaGestionada, _empresaId),
            Tramo(2, 2, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        resultado.Valor.Select(r => r.Estado).Should().Equal(EstadoTramoCreado.Creado, EstadoTramoCreado.Rechazado);
    }

    [Fact]
    public async Task Una_fecha_de_emision_futura_en_cualquier_tramo_no_crea_ninguno()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var futura = new TramoACrear(2, 2, ClaseTitular.EmpresaGestionada, _empresaId, _tipoId,
            DiaDeNegocio.Hoy().AddDays(1), null, false);

        var resultado = await Handler().Handle(
            Comando(Tramo(1, 1, ClaseTitular.EmpresaGestionada, _empresaId), futura), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(CrearDocumentosDesdeDivisionCommandHandler.ErrorTramosInvalidos);
        resultado.Error.Mensaje.Should().Be("La fecha de emisión no puede ser futura.");
        _mediator.Altas.Should().BeEmpty();
        _almacen.Guardados.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_tipo_fuera_del_catalogo_no_crea_ninguno()
    {
        var ajeno = new TramoACrear(2, 2, ClaseTitular.EmpresaGestionada, _empresaId, Guid.NewGuid(), Emision, null, false);

        var resultado = await Handler().Handle(
            Comando(Tramo(1, 1, ClaseTitular.EmpresaGestionada, _empresaId), ajeno), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(CrearDocumentosDesdeDivisionCommandHandler.ErrorTramosInvalidos);
        _mediator.Altas.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_la_herramienta_no_esta_disponible_no_hace_nada()
    {
        var resultado = await Handler(disponible: false).Handle(
            Comando(Tramo(1, 1, ClaseTitular.EmpresaGestionada, _empresaId)), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(PrepararDivisionPdfQueryHandler.ErrorNoDisponible);
        _mediator.Altas.Should().BeEmpty();
    }

    [Fact]
    public void El_validador_exige_tramos_y_acota_el_original()
    {
        var validador = new CrearDocumentosDesdeDivisionCommandValidator();

        validador.Validate(Comando()).IsValid.Should().BeFalse();
        validador.Validate(Comando(Tramo(1, 1, ClaseTitular.EmpresaGestionada, _empresaId))).IsValid.Should().BeTrue();
    }

    private TramoACrear[] TresTramos() =>
    [
        Tramo(1, 1, ClaseTitular.EmpresaGestionada, _empresaId),
        Tramo(2, 2, ClaseTitular.EmpresaGestionada, _empresaId),
        Tramo(3, 3, ClaseTitular.EmpresaGestionada, _empresaId),
    ];

    /// <summary>
    /// El contexto de ejecución de antes de lanzar el lote, sin la marca que la puerta pone en el flujo de la operación que la
    /// tiene. Se captura al empezar el test, antes del lote.
    /// </summary>
    private static ExecutionContext FlujoFueraDeLaPuerta() =>
        ExecutionContext.Capture() ?? throw new InvalidOperationException("El flujo del contexto de ejecución está suprimido.");

    /// <summary>
    /// Lanza una operación fuera del flujo que tiene la puerta, como llegan la revalidación del circuito (desde su propio
    /// temporizador) y el cierre del circuito: la puerta es reentrante por flujo asíncrono, y una operación lanzada desde el
    /// flujo del lote entraría sin esperar. Corre en este mismo hilo con el contexto de <paramref name="fueraDeLaPuerta"/> y
    /// vuelve en cuanto la operación llega a su primera espera (en la puerta, si el lote la tiene), así que el orden no depende
    /// de que el planificador conceda un hilo. Con Task.Run y esperas de 5 s, un grupo de hilos saturado en CI dejaba seguir al
    /// lote antes de que la operación llegase a la puerta (#2244).
    /// </summary>
    private static T DesdeOtroFlujo<T>(ExecutionContext fueraDeLaPuerta, Func<T> lanzar)
        where T : Task
    {
        T? tarea = null;
        ExecutionContext.Run(fueraDeLaPuerta, _ => tarea = lanzar(), null);
        return tarea!;
    }

    [Fact]
    public async Task Por_tramos_la_revalidacion_del_circuito_entra_entre_dos_tramos_y_su_revocacion_corta_el_lote()
    {
        var tenant = new TenantCambiante(_tenantId);
        var puerta = new PuertaAccesoDatos();
        var pantalla = new PantallaPorLaPuerta(puerta, Handler(tenantActual: tenant));
        var fueraDelLote = FlujoFueraDeLaPuerta();
        Task? revalidacion = null;
        var revalidacionEsperandoEnLaPuerta = false;
        // Mientras el primer tramo tiene la puerta, vence el intervalo de la revalidación del circuito: espera en la puerta y,
        // al entrar, retira la selección porque la cartera se revocó.
        _divisor.DuranteLaExtraccion = pagina =>
        {
            if (pagina != 1)
                return;
            revalidacion = DesdeOtroFlujo(fueraDelLote, () => puerta.EjecutarAsync(() =>
            {
                tenant.TenantId = null;
                return Task.CompletedTask;
            }));
            revalidacionEsperandoEnLaPuerta = !revalidacion.IsCompleted && tenant.TenantId is not null;
        };

        var resultado = await CreacionDivisionPdfPorTramos.CrearAsync(
            pantalla, [1, 2, 3], "paquete.pdf", _tenantId, _empresaId, TresTramos(), NullLogger.Instance, CancellationToken.None);

        revalidacionEsperandoEnLaPuerta.Should().BeTrue("la revalidación llegó a la puerta mientras el primer tramo la tenía");
        await revalidacion!;
        resultado.Valor.Select(r => r.Estado).Should().Equal(EstadoTramoCreado.Creado, EstadoTramoCreado.Rechazado, EstadoTramoCreado.Rechazado);
        resultado.Valor.Skip(1).Should().OnlyContain(r => r.CodigoError ==
            CrearDocumentosDesdeDivisionCommandHandler.PrefijoNoIntentado + CrearDocumentosDesdeDivisionCommandHandler.ErrorTenantCruzado);
        _mediator.Altas.Should().ContainSingle("tras la revalidación no se crea nada más en el Tenant retirado");
        _divisor.Extraidos.Should().Equal([(1, 1)]);
        pantalla.Indices.Should().Equal(0, 1);
    }

    [Fact]
    public async Task Al_cerrarse_el_circuito_a_mitad_del_lote_por_tramos_el_cierre_lo_ve_terminar_y_se_conserva_lo_creado()
    {
        var puerta = new PuertaAccesoDatos();
        var pantalla = new PantallaPorLaPuerta(puerta, Handler());
        var fueraDelLote = FlujoFueraDeLaPuerta();
        Task<bool>? cierre = null;
        var cierreEsperandoAlLote = false;
        _divisor.DuranteLaExtraccion = pagina =>
        {
            if (pagina != 2)
                return;
            // Como LiberacionDeAccesoADatosAlCerrarCircuito, que llama a CerrarAsync desde el flujo del circuito: cancela
            // AlCerrarse antes de su primera espera y se queda esperando a la operación en vuelo, así que el cierre llega
            // mientras se extrae el tramo 2.
            cierre = DesdeOtroFlujo(fueraDelLote, () => puerta.CerrarAsync(TimeSpan.FromSeconds(10)));
            cierreEsperandoAlLote = puerta.AlCerrarse.IsCancellationRequested && !cierre.IsCompleted;
        };

        var resultado = await CreacionDivisionPdfPorTramos.CrearAsync(
            pantalla, [1, 2, 3], "paquete.pdf", _tenantId, _empresaId, TresTramos(), NullLogger.Instance, puerta.AlCerrarse);

        cierreEsperandoAlLote.Should().BeTrue("el cierre canceló AlCerrarse y quedó esperando al lote mientras se extraía el tramo 2");
        (await cierre!).Should().BeTrue("el lote soltó la puerta antes de que el cierre dispusiera el scope");
        resultado.Valor.Select(r => r.Estado).Should().Equal(EstadoTramoCreado.Creado, EstadoTramoCreado.Rechazado, EstadoTramoCreado.Rechazado);
        resultado.Valor.Skip(1).Should().OnlyContain(r => r.CodigoError ==
            CrearDocumentosDesdeDivisionCommandHandler.PrefijoNoIntentado + CrearDocumentosDesdeDivisionCommandHandler.ErrorLoteCancelado);
        _mediator.Altas.Should().ContainSingle();
        _almacen.Guardados.Should().ContainSingle("el tramo cancelado antes del alta retira su archivo");
        _divisor.Extraidos.Should().Equal([(1, 1), (2, 2)]);
    }

    private Task<Result<IReadOnlyList<ResultadoTramoCreado>>> PorTramosAsync(CrearDocumentosDesdeDivisionCommandHandler handler) =>
        CreacionDivisionPdfPorTramos.CrearAsync(new PantallaPorLaPuerta(new PuertaAccesoDatos(), handler), [1, 2, 3], "paquete.pdf",
            _tenantId, _empresaId, TresTramos(), NullLogger.Instance, CancellationToken.None);

    [Fact]
    public async Task Por_tramos_un_proceso_aparte_sin_confirmar_tras_un_tramo_creado_retiene_la_entrada_en_los_que_faltan()
    {
        _divisor.LanzarAlExtraer = (2, new EntradaPdfRetenidaException());

        var resultado = await PorTramosAsync(Handler());

        resultado.Valor.Select(r => r.Estado).Should().Equal(EstadoTramoCreado.Creado, EstadoTramoCreado.Rechazado, EstadoTramoCreado.Rechazado);
        resultado.Valor.Skip(1).Should().OnlyContain(r => r.EntradaRetenida
            && r.CodigoError == CrearDocumentosDesdeDivisionCommandHandler.PrefijoNoIntentado + CrearDocumentosDesdeDivisionCommandHandler.ErrorSinTurno);
        _divisor.Extraidos.Should().Equal([(1, 1)]);
    }

    [Fact]
    public async Task Por_tramos_un_alta_sin_confirmar_cuenta_como_creada_y_la_falta_de_turno_despues_corta_sin_lanzar()
    {
        _mediator.LanzarEnAlta = intento => intento == 1 ? new TimeoutException("sin respuesta") : null;
        _divisor.LanzarAlExtraer = (2, new PresupuestoMemoriaAgotadoException());

        var resultado = await PorTramosAsync(Handler());

        resultado.Valor.Select(r => r.Estado).Should().Equal(EstadoTramoCreado.SinConfirmar, EstadoTramoCreado.Rechazado, EstadoTramoCreado.Rechazado);
        resultado.Valor.Should().OnlyContain(r => !r.EntradaRetenida);
    }

    [Fact]
    public async Task Por_tramos_sin_turno_en_el_primer_tramo_lanza_para_que_la_pantalla_conserve_el_original()
    {
        _divisor.LanzarAlExtraer = (1, new PresupuestoMemoriaAgotadoException());

        var crear = () => PorTramosAsync(Handler());

        await crear.Should().ThrowAsync<PresupuestoMemoriaAgotadoException>();
        _mediator.Altas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Por_tramos_una_cancelacion_o_un_proceso_sin_confirmar_en_el_primer_tramo_lanza_sin_seguir(bool retenida)
    {
        // Sin nada creado, la pantalla tiene que ver la excepción: la entrada retenida retiene la reserva del original, y la
        // cancelación es el cierre del circuito. Un resultado parcial vacío soltaría la reserva o seguiría con el lote.
        Exception excepcion = retenida ? new EntradaPdfRetenidaException() : new OperationCanceledException();
        _divisor.LanzarAlExtraer = (1, excepcion);

        var crear = () => PorTramosAsync(Handler());

        (await crear.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(excepcion);
        _mediator.Altas.Should().BeEmpty();
        _divisor.Extraidos.Should().BeEmpty();
    }

    [Fact]
    public async Task Por_tramos_un_primer_tramo_rechazado_y_un_corte_en_el_segundo_devuelve_el_fallo_y_no_un_resultado_parcial()
    {
        // Sin nada creado no hay lista que conservar: la pantalla sigue con el original y la persona ve por qué se cortó.
        var tenant = new TenantCambiante(_tenantId);
        _mediator.RechazarAlta = n => n == 1 ? Error.Crear("Documento.Fallo", "Rechazado por el alta") : null;
        _mediator.DuranteElAlta = intento => { if (intento == 1) tenant.TenantId = Guid.NewGuid(); };

        var resultado = await PorTramosAsync(Handler(tenantActual: tenant));

        resultado.EsExitoso.Should().BeFalse();
        resultado.Error.Codigo.Should().Be(CrearDocumentosDesdeDivisionCommandHandler.ErrorTenantCruzado);
        _mediator.Altas.Should().BeEmpty("la única alta intentada se rechazó, y el segundo tramo se cortó antes de intentar la suya");
    }

    [Fact]
    public async Task Por_tramos_un_fallo_antes_de_crear_nada_devuelve_ese_fallo_sin_seguir()
    {
        var resultado = await PorTramosAsync(Handler(tenant: Guid.NewGuid()));

        resultado.Error.Codigo.Should().Be(CrearDocumentosDesdeDivisionCommandHandler.ErrorTenantCruzado);
        _divisor.Extraidos.Should().BeEmpty();
    }

    [Fact]
    public async Task Por_tramos_una_excepcion_al_comprobar_un_tramo_con_otro_ya_creado_corta_sin_perder_lo_creado()
    {
        // Las comprobaciones corren ya en cada tramo: una conexión que se cae al leer el catálogo del segundo no puede tirar la
        // lista de lo creado, o la persona repetiría el lote y duplicaría el primero.
        _mediator.LanzarEnCatalogo = lectura => lectura == 2 ? new InvalidOperationException("conexión rota") : null;

        var resultado = await PorTramosAsync(Handler());

        resultado.Valor.Select(r => r.Estado).Should().Equal(EstadoTramoCreado.Creado, EstadoTramoCreado.Rechazado, EstadoTramoCreado.Rechazado);
        resultado.Valor.Skip(1).Should().OnlyContain(r => r.CodigoError ==
            CrearDocumentosDesdeDivisionCommandHandler.PrefijoNoIntentado + CrearDocumentosDesdeDivisionCommandHandler.ErrorFalloInterno);
        _mediator.Altas.Should().ContainSingle();
    }

    /// <summary>
    /// Como la pantalla con el pipeline real: cada Command pasa por <see cref="SerializacionAccesoDatosBehavior{TRequest,TResponse}"/>
    /// con la misma <see cref="PuertaAccesoDatos"/> que la revalidación, hasta el handler de verdad.
    /// </summary>
    private sealed class PantallaPorLaPuerta(PuertaAccesoDatos puerta, CrearDocumentosDesdeDivisionCommandHandler handler) : IMediator
    {
        public List<int?> Indices { get; } = [];

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            var comando = (CrearDocumentosDesdeDivisionCommand)request;
            Indices.Add(comando.Indice);
            var serializacion = new SerializacionAccesoDatosBehavior<CrearDocumentosDesdeDivisionCommand, Result<IReadOnlyList<ResultadoTramoCreado>>>(puerta);
            object respuesta = await serializacion.Handle(comando, token => handler.Handle(comando, token), cancellationToken);
            return (TResponse)respuesta;
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification =>
            throw new NotSupportedException();
    }

    private sealed class Disponibilidad(bool disponible) : IDisponibilidadHerramientasPdf
    {
        public ValueTask<bool> EstaDisponibleAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(disponible);
    }

    private sealed class TenantFijo(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    /// <summary>El Tenant activo de una sesión Blazor: el selector lo cambia mientras el lote espera.</summary>
    private sealed class TenantCambiante(Guid tenantId) : ITenantActual
    {
        public Guid? TenantId { get; set; } = tenantId;
    }

    private sealed class DivisorFalso : IDivisorPdf
    {
        public List<(int, int)> Extraidos { get; } = [];
        public int? PaginaEnorme { get; set; }
        public long TamanoEnorme { get; set; } = LimitesArchivoSubido.TamanoMaximoBytes + 1;

        /// <summary>Como el divisor real: un tramo que pasaría la cota pedida falla con DemasiadoGrande al escribirse.</summary>
        public bool RespetaCota { get; set; }
        public List<long> Cotas { get; } = [];

        /// <summary>Si está, lo lanza la extracción de esa página, como el proceso aparte sin turno o sin constar terminado.</summary>
        public (int Pagina, Exception Excepcion)? LanzarAlExtraer { get; set; }

        /// <summary>Lo que pasa mientras se espera la extracción de esa página (el selector cambia el Tenant, por ejemplo).</summary>
        public Action<int>? DuranteLaExtraccion { get; set; }

        /// <summary>Esa página agota el proceso aparte (memoria, tiempo o muerte), como un PDF hostil.</summary>
        public int? PaginaDemasiadoCompleja { get; set; }

        public Task<Result<IPdfParaDividir>> AbrirAsync(byte[] contenidoPdf, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Exito<IPdfParaDividir>(new Abierto(this)));

        private sealed class Abierto(DivisorFalso divisor) : IPdfParaDividir
        {
            public int NumeroPaginas => 6;
            public bool EstaFirmado => false;

            public Task<Result<byte[]>> ExtraerPaginasAsync(int paginaInicial, int paginaFinal, long tamanoMaximoBytes, CancellationToken cancellationToken)
            {
                if (divisor.LanzarAlExtraer is { } lanzar && lanzar.Pagina == paginaInicial)
                    throw lanzar.Excepcion;
                divisor.DuranteLaExtraccion?.Invoke(paginaInicial);
                divisor.Extraidos.Add((paginaInicial, paginaFinal));
                divisor.Cotas.Add(tamanoMaximoBytes);
                if (paginaInicial == divisor.PaginaDemasiadoCompleja)
                    return Task.FromResult(Result.Fallo<byte[]>(Error.Crear(ErroresDivisorPdf.DemasiadoComplejo, "El PDF es demasiado complejo.")));
                var tamano = paginaInicial == divisor.PaginaEnorme ? divisor.TamanoEnorme : 8;
                return Task.FromResult(divisor.RespetaCota && tamano > tamanoMaximoBytes
                    ? Result.Fallo<byte[]>(Error.Crear(ErroresDivisorPdf.DemasiadoGrande, "El tramo supera el tamaño que se puede preparar."))
                    : Result.Exito(new byte[tamano]));
            }

            public void Dispose()
            {
            }
        }
    }

    /// <summary>
    /// Como el almacenamiento real: guarda con el Tenant activo, que lee al entrar y no compara con nadie, y solo retira un
    /// archivo con el mismo Tenant activo con el que se guardó (con otro, no lo encuentra y no hace nada).
    /// </summary>
    private sealed class AlmacenEnMemoria : IFileStorageService
    {
        public Dictionary<string, long> Guardados { get; } = [];
        public Dictionary<string, Guid?> TenantDeCadaGuardado { get; } = [];
        public List<(string Archivo, Guid? Tenant)> Eliminaciones { get; } = [];
        public string? FallarEn { get; set; }
        public Exception? FalloAlEliminar { get; set; }
        public ITenantActual? Tenant { get; set; }

        /// <summary>Lo que pasa durante la espera del guardado de ese archivo, ya escrito.</summary>
        public Action<string>? DuranteElGuardado { get; set; }

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default)
        {
            if (nombreArchivoOriginal == FallarEn)
                throw new IOException("disco lleno");

            Guardados[nombreArchivoOriginal] = contenido.Length;
            TenantDeCadaGuardado[nombreArchivoOriginal] = Tenant?.TenantId;
            DuranteElGuardado?.Invoke(nombreArchivoOriginal);
            return Task.FromResult(nombreArchivoOriginal);
        }

        public Task<Stream> AbrirAsync(string archivoUrl, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task EliminarAsync(string archivoUrl, CancellationToken cancellationToken = default)
        {
            Eliminaciones.Add((archivoUrl, Tenant?.TenantId));
            if (FalloAlEliminar is { } fallo)
                throw fallo;
            if (TenantDeCadaGuardado.GetValueOrDefault(archivoUrl) == Tenant?.TenantId)
                Guardados.Remove(archivoUrl);
            return Task.CompletedTask;
        }
    }

    private sealed class MediatorDeDivision : IMediator
    {
        public Result<CatalogoDivisionPdf>? Catalogo { get; set; }
        public List<CrearDocumentoCommand> Altas { get; } = [];
        public Func<int, Error?> RechazarAlta { get; set; } = _ => null;
        public Func<int, Exception?> LanzarEnAlta { get; set; } = _ => null;

        /// <summary>Si devuelve algo, lo lanza esa lectura del catálogo (la primera es 1): una conexión que se cae, por ejemplo.</summary>
        public Func<int, Exception?> LanzarEnCatalogo { get; set; } = _ => null;
        private int _intentos;
        private int _catalogos;

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is ObtenerCatalogoDivisionPdfQuery && LanzarEnCatalogo(++_catalogos) is { } fallo)
                throw fallo;

            object respuesta = request switch // el tipo real lo fija el handler
            {
                ObtenerCatalogoDivisionPdfQuery => Catalogo!,
                CrearDocumentoCommand alta => Alta(alta),
                _ => throw new NotSupportedException(request.GetType().Name)
            };

            return Task.FromResult((TResponse)respuesta);
        }

        /// <summary>Lo que pasa durante la espera de ese intento de alta.</summary>
        public Action<int>? DuranteElAlta { get; set; }

        private Result<Guid> Alta(CrearDocumentoCommand alta)
        {
            DuranteElAlta?.Invoke(_intentos + 1);
            if (LanzarEnAlta(++_intentos) is { } excepcion)
                throw excepcion;

            return RechazarAlta(Altas.Count + 1) is { } error
                ? Rechazar(alta, error)
                : Aceptar(alta);
        }

        private Result<Guid> Aceptar(CrearDocumentoCommand alta)
        {
            Altas.Add(alta);
            return Result.Exito(Guid.NewGuid());
        }

        private static Result<Guid> Rechazar(CrearDocumentoCommand _, Error error) => Result.Fallo<Guid>(error);

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification =>
            throw new NotSupportedException();
    }
}
