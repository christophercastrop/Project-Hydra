using CaeManager.Web.Components.Layout;
using AngleSharp.Dom;
using Bunit;
using Bunit.TestDoubles;
using CaeManager.Application.Common;
using CaeManager.Application.Centros;
using CaeManager.Application.Empresas.Queries.ObtenerCentrosConActividadDeEmpresa;
using CaeManager.Application.Subcontratas.Queries.ObtenerCentrosConActividadDeSubcontrata;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentos;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentoPorId;
using CaeManager.Application.Vehiculos.Commands.GuardarNotaInternaVehiculo;
using CaeManager.Application.Vehiculos.Queries.ObtenerVehiculoPorId;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Documentos.Components;
using CaeManager.Web.Features.Vehiculos.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Vehículo 360, página (<see cref="VehiculoDetalle"/>) contra su mockup
/// «Vehiculo 360 página TALVEG.dc.html», primer incremento: identidad con
/// anillo de documentos registrados al día, sin banda de incidencias,
/// pestañas Documentación e Historial con la activa en <c>?pestana=</c>,
/// lateral Información, y lo que pierde el rol Consulta. Prueban efectos (qué
/// se ve, qué consultas salen, qué panel queda abierto); bUnit no evalúa CSS.
///
/// <para>
/// <c>PestanaHistorial</c> es el mismo componente del panel, con sus propios
/// tests: aquí va en stub y se comprueba con qué entidad se monta.
/// <c>DrawerGestionDocumento</c> se monta de verdad (la página lo guarda por
/// <c>@ref</c>), pero ningún test lo abre: su alta tiene sus tests.
/// </para>
/// </summary>
public partial class Vehiculo360PaginaTests : BunitContext
{
    private static readonly DateOnly Hoy = DiaDeNegocio.Hoy();

    /// <summary>BotonCopiar importa ./js/clipboard.js; Pestanas enfoca por interop.</summary>
    public Vehiculo360PaginaTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        JSInterop.SetupModule("./js/cajas-ficha.js").Setup<double[]>("medirAlturas", _ => true).SetResult([200, 100]);
        ComponentFactories.AddStub<PestanaHistorial>();
    }

    private sealed class MediatorFalso : IMediator
    {
        public Dictionary<Guid, VehiculoDetalleDto> Detalles { get; } = [];
        public List<DocumentoListaDto> Documentos { get; } = [];

        /// <summary>Total que declara la consulta; null = los que devuelve.</summary>
        public int? TotalDocumentos { get; set; }

        public bool FallaDocumentos { get; set; }
        public List<CentroConActividadDto> Centros { get; } = [];
        public bool FallaCentros { get; set; }
        public TaskCompletionSource? DocumentosPendientes { get; set; }
        public Dictionary<Guid, TaskCompletionSource<IReadOnlyList<CentroConActividadDto>>> CentrosPendientes { get; } = [];

        /// <summary>Si está, la consulta de detalle de ese Vehículo no responde hasta que se complete.</summary>
        public Dictionary<Guid, TaskCompletionSource> Compuertas { get; } = [];
        public ListaSegura<object> Enviadas { get; } = [];
        public IReadOnlyList<CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector.TrabajadorSelectorDto> TrabajadoresFicha { get; set; } = [];
        public Result ResultadoFicha { get; set; } = Result.Exito();

        /// <summary>Lo que responde el servidor a «Guardar» de la nota, y la ficha que entrega la relectura posterior.</summary>
        public Result ResultadoNota { get; set; } = Result.Exito();
        public VehiculoDetalleDto? DetalleTrasGuardarNota { get; set; }
        public Exception? ExcepcionAlGuardarNota { get; set; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);
            if (request is ObtenerDocumentosQuery && DocumentosPendientes is { } documentos)
                return ResponderTrasAsync<TResponse>(documentos.Task, request);
            var empresa = request switch
            {
                ObtenerCentrosConActividadDeEmpresaQuery e => (Guid?)e.EmpresaId,
                ObtenerCentrosConActividadDeSubcontrataQuery s => s.SubcontrataId,
                _ => null
            };
            if (empresa is { } empresaId && CentrosPendientes.TryGetValue(empresaId, out var pendiente))
                return CentrosTrasAsync<TResponse>(pendiente.Task);
            return request is ObtenerVehiculoPorIdQuery q && Compuertas.TryGetValue(q.Id, out var compuerta)
                ? ResponderTrasAsync<TResponse>(compuerta.Task, request)
                : Task.FromResult((TResponse)Responder(request)!);
        }

        private static async Task<TResponse> CentrosTrasAsync<TResponse>(Task<IReadOnlyList<CentroConActividadDto>> tarea) => (TResponse)(object)await tarea;

        private async Task<TResponse> ResponderTrasAsync<TResponse>(Task compuerta, object request)
        {
            await compuerta;
            return (TResponse)Responder(request)!;
        }

        private object? Responder(object request) => request switch
        {
            ObtenerVehiculoPorIdQuery q => Detalles.GetValueOrDefault(q.Id),
            CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector.ObtenerTrabajadoresParaSelectorQuery => TrabajadoresFicha,
            CaeManager.Application.Vehiculos.Commands.EditarFichaVehiculo.EditarFichaVehiculoCommand => ResultadoFicha,
            ObtenerCentrosConActividadDeEmpresaQuery or ObtenerCentrosConActividadDeSubcontrataQuery when FallaCentros => throw new InvalidOperationException("Fallo de Centros simulado"),
            ObtenerCentrosConActividadDeEmpresaQuery or ObtenerCentrosConActividadDeSubcontrataQuery => Centros,
            GuardarNotaInternaVehiculoCommand => ResponderGuardarNota(),
            CaeManager.Application.Vehiculos.Commands.EliminarVehiculo.EliminarVehiculoCommand
                or CaeManager.Application.Vehiculos.Commands.RestaurarVehiculo.RestaurarVehiculoCommand => Result.Exito(),
            ObtenerDocumentosQuery when FallaDocumentos => throw new InvalidOperationException("fallo simulado"),
            ObtenerDocumentosQuery => new ResultadoPaginado<DocumentoListaDto>(
                Documentos.ToList(), TotalDocumentos ?? Documentos.Count, 1, 50),
            ObtenerDocumentoPorIdQuery => null,
            _ => throw new NotSupportedException($"Consulta no prevista en este test: {request.GetType().Name}.")
        };

        private Result ResponderGuardarNota()
        {
            if (ExcepcionAlGuardarNota is { } excepcion)
                throw excepcion;
            if (ResultadoNota.EsExitoso && DetalleTrasGuardarNota is { } tras)
                Detalles[tras.Id] = tras;
            return ResultadoNota;
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            Task.CompletedTask;

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            Task.FromResult<object?>(null);

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    /// <summary>La página monta el editor documental real; estos servicios también permiten observar su lectura por id.</summary>
    private sealed class AlmacenArchivosQueNadieDebeTocar : IFileStorageService
    {
        private static Exception NoDeberia() =>
            new NotSupportedException("Ningún test de la ficha abre archivos; si esto salta, la página cambió de camino.");

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) => throw NoDeberia();
        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) => throw NoDeberia();
        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) => throw NoDeberia();
    }

    private sealed class ConversorQueNadieDebeTocar : IConversorWordPdfService
    {
        public Task<byte[]> ConvertirAPdfAsync(byte[] contenidoDocx, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Ningún test de la ficha convierte nada; si esto salta, la página cambió de camino.");
    }

    private MediatorFalso Registrar(MediatorFalso mediador, string rol = Roles.GestorCae)
    {
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddScoped<IFileStorageService, AlmacenArchivosQueNadieDebeTocar>();
        Services.AddScoped<IConversorWordPdfService, ConversorQueNadieDebeTocar>();
        Services.AddLogging();
        Services.AddLocalization();
        this.ConRolDeEscritura(rol);
        SetRendererInfo(new RendererInfo("Server", isInteractive: true));
        return mediador;
    }

    private IRenderedComponent<VehiculoDetalle> Renderizar(Guid id, string? consulta = null)
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo($"vehiculos/{id}{consulta}");
        var cut = Render<VehiculoDetalle>(p => p.Add(x => x.VehiculoId, id));
        cut.WaitForAssertion(() => cut.FindAll(".cabecera-identidad, .estado-vacio").Should().NotBeEmpty());
        return cut;
    }

    [Fact]
    public async Task Eliminar_vehiculo_pregunta_antes_vuelve_al_listado_y_su_aviso_ofrece_Deshacer()
    {
        var (id, mediador) = CamionGrua(empleadorEsEmpresa: true);
        Registrar(mediador);
        var cut = Renderizar(id);

        await cut.Find(".cabecera-identidad .menu-acciones-disparador").ClickAsync();
        await cut.FindAll(".cabecera-identidad .menu-acciones-item").Single(b => b.TextContent.Trim() == "Eliminar vehículo").ClickAsync();
        mediador.Enviadas.Should().NotContain(p => p is CaeManager.Application.Vehiculos.Commands.EliminarVehiculo.EliminarVehiculoCommand,
            "eliminar pregunta antes");
        await cut.FindAll("button").Last(b => b.ClassList.Any(c => c.Contains("destructivo"))).ClickAsync();

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<CaeManager.Application.Vehiculos.Commands.EliminarVehiculo.EliminarVehiculoCommand>()
            .Should().ContainSingle().Which.Id.Should().Be(id));
        new Uri(Services.GetRequiredService<NavigationManager>().Uri).AbsolutePath.Should().Be("/vehiculos");

        var avisos = Services.GetRequiredService<ToastService>();
        var aviso = avisos.Mensajes.Should().ContainSingle(m => m.TextoAccion == "Deshacer").Subject;
        await cut.InvokeAsync(() => avisos.EjecutarAccionAsync(aviso.Id));

        mediador.Enviadas.OfType<CaeManager.Application.Vehiculos.Commands.RestaurarVehiculo.RestaurarVehiculoCommand>()
            .Should().ContainSingle().Which.Id.Should().Be(id);
        new Uri(Services.GetRequiredService<NavigationManager>().Uri).AbsolutePath.Should().Be($"/vehiculos/{id}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Centros_orientativos_reutilizan_el_lector_de_su_Empresa_empleadora(bool empleadorEsEmpresa)
    {
        var (id, mediador) = CamionGrua(empleadorEsEmpresa: empleadorEsEmpresa);
        var centroId = Guid.NewGuid();
        mediador.Centros.Add(new(centroId, "Centro Norte", "Cliente Norte", 3));
        Registrar(mediador);
        var cut = Renderizar(id, "?pestana=centros");
        cut.WaitForAssertion(() => cut.FindAll($"a[href='/centros/{centroId}']").Should().ContainSingle());
        cut.Markup.Should().Contain("El vehículo no está asignado a ningún Centro ni Visita.").And.Contain("Esta lista es orientativa");
        cut.Find(".fila-relacion").TextContent.Should().Contain("Cliente Norte").And.NotContain("%");
        cut.Find(".fila-relacion").GetAttribute("data-tono").Should().BeNull();
        if (empleadorEsEmpresa)
        {
            mediador.Enviadas.OfType<ObtenerCentrosConActividadDeEmpresaQuery>().Should().ContainSingle().Which.EmpresaId.Should().Be(mediador.Detalles[id].EmpresaId!.Value);
            mediador.Enviadas.OfType<ObtenerCentrosConActividadDeSubcontrataQuery>().Should().BeEmpty();
        }
        else
        {
            mediador.Enviadas.OfType<ObtenerCentrosConActividadDeSubcontrataQuery>().Should().ContainSingle().Which.SubcontrataId.Should().Be(mediador.Detalles[id].SubcontrataId!.Value);
            mediador.Enviadas.OfType<ObtenerCentrosConActividadDeEmpresaQuery>().Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Centros_se_cargan_solo_al_abrir_su_pestana_y_se_conservan_los_parametros()
    {
        var (id, mediador) = CamionGrua();
        Registrar(mediador);
        var cut = Renderizar(id, "?extra=conservar");
        mediador.Enviadas.OfType<ObtenerCentrosConActividadDeEmpresaQuery>().Should().BeEmpty();
        await cut.FindAll("[role=tab]").Single(t => t.TextContent.Contains("Centros de su empleador")).ClickAsync();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Sin actividad en Centros visibles de su Empresa empleadora"));
        new Uri(Services.GetRequiredService<NavigationManager>().Uri).Query.Should().Contain("pestana=centros").And.Contain("extra=conservar");
        await cut.FindAll("[role=tab]").Single(t => t.TextContent.StartsWith("Documentación")).ClickAsync();
        await cut.FindAll("[role=tab]").Single(t => t.TextContent.Contains("Centros de su empleador")).ClickAsync();
        mediador.Enviadas.OfType<ObtenerCentrosConActividadDeEmpresaQuery>().Should().ContainSingle();
    }

    [Fact]
    public async Task Centros_no_arrancan_otra_lectura_mientras_Documentacion_esta_en_curso()
    {
        var (id, mediador) = CamionGrua();
        var documentos = new TaskCompletionSource();
        mediador.DocumentosPendientes = documentos;
        Registrar(mediador);
        var cut = Renderizar(id);
        var primeraAccion = cut.FindAll("[role=tab]").Single(t => t.TextContent.Contains("Centros de su empleador")).ClickAsync();
        mediador.Enviadas.OfType<ObtenerCentrosConActividadDeEmpresaQuery>().Should().BeEmpty();
        documentos.SetResult();
        await primeraAccion;
        await cut.InvokeAsync(() => Task.CompletedTask);
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<ObtenerCentrosConActividadDeEmpresaQuery>().Should().ContainSingle());
    }

    [Fact]
    public async Task Error_de_Centros_no_se_disfraza_de_vacio_y_se_puede_reintentar()
    {
        var (id, mediador) = CamionGrua();
        mediador.FallaCentros = true;
        Registrar(mediador);
        var cut = Renderizar(id, "?pestana=centros");
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("No pudimos cargar los Centros de su Empresa empleadora"));
        cut.Markup.Should().NotContain("Sin actividad en Centros visibles de su Empresa empleadora");
        mediador.FallaCentros = false;
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Reintentar").ClickAsync();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Sin actividad en Centros visibles de su Empresa empleadora"));
    }

    [Fact]
    public async Task Respuesta_tardia_de_Centros_no_mezcla_Vehiculos_de_distintas_Empresas_empleadoras()
    {
        var (id, mediador) = CamionGrua();
        var siguiente = Guid.NewGuid();
        mediador.Detalles[siguiente] = mediador.Detalles[id] with { Id = siguiente, EmpresaId = Guid.NewGuid(), Nombre = "Vehículo nuevo" };
        var pendiente = new TaskCompletionSource<IReadOnlyList<CentroConActividadDto>>();
        mediador.CentrosPendientes[mediador.Detalles[id].EmpresaId!.Value] = pendiente;
        Registrar(mediador);
        var cut = Renderizar(id, "?pestana=centros");
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<ObtenerCentrosConActividadDeEmpresaQuery>().Should().ContainSingle());
        cut.Render(p => p.Add(x => x.VehiculoId, siguiente));
        pendiente.SetResult([new(Guid.NewGuid(), "Centro anterior", "Cliente anterior", 1)]);
        await cut.InvokeAsync(() => Task.CompletedTask);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Vehículo nuevo").And.NotContain("Centro anterior"));
    }

    private static DocumentoListaDto Documento(string tipo, EstadoDocumento estado, DateOnly? vence) =>
        new(Guid.NewGuid(), AmbitoAplicacion.Vehiculo, "Camión grúa", tipo, Hoy.AddDays(-350), vence, estado, null, []);

    /// <summary>
    /// El «Camión grúa» de la maqueta: ITV vencida hace 36 días, seguro por
    /// vencer, ficha técnica sin confirmar y permiso que no caduca. 2 de 4.
    /// </summary>
    private static (Guid Id, MediatorFalso Mediador) CamionGrua(Guid? empresaId = null, bool empleadorEsEmpresa = true)
    {
        var id = Guid.NewGuid();
        var mediador = new MediatorFalso();
        mediador.Detalles[id] = new VehiculoDetalleDto(
            id,
            empleadorEsEmpresa ? empresaId ?? Guid.NewGuid() : null,
            empleadorEsEmpresa ? null : Guid.NewGuid(),
            "Montajes Skynet S.L.", "Camión grúa", "Iveco Daily", "9012 GHI", Guid.NewGuid(),
            new FraccionCumplimiento(AlDia: 2, Requeridos: 4), EstadoDocumento.Vencido, Notas: null, NotaInternaVisible: true);
        mediador.Documentos.AddRange(
        [
            Documento("ITV", EstadoDocumento.Vencido, Hoy.AddDays(-36)),
            Documento("Seguro", EstadoDocumento.Urgente, Hoy.AddDays(11)),
            Documento("Ficha técnica", EstadoDocumento.SinConfirmar, null),
            Documento("Permiso de circulación", EstadoDocumento.SinCaducidad, null)
        ]);
        return (id, mediador);
    }

    private static (Guid Id, MediatorFalso Mediador) RecienCreado()
    {
        var id = Guid.NewGuid();
        var mediador = new MediatorFalso();
        mediador.Detalles[id] = new VehiculoDetalleDto(
            id, Guid.NewGuid(), null, "Montajes Skynet S.L.", "Furgoneta nueva", "Transit", "0001 AAA", Guid.NewGuid(),
            FraccionCumplimiento.SinRequisitos, null, Notas: null, NotaInternaVisible: true);
        return (id, mediador);
    }

    [Fact]
    public void Con_la_Empresa_eliminada_la_ficha_la_nombra_sin_enlace()
    {
        var empresaId = Guid.NewGuid();
        var (id, mediador) = CamionGrua(empresaId);
        mediador.Detalles[id] = mediador.Detalles[id] with { EmpleadorNombre = "Nombre que no se pinta", EmpleadorEliminado = true };
        Registrar(mediador);

        var cut = Renderizar(id);

        cut.Find(".cabecera-identidad").TextContent.Should().Contain("Empresa eliminada");
        cut.Markup.Should().NotContain("Nombre que no se pinta");
        cut.FindAll($"a[href='/empresas/{empresaId}']").Should().BeEmpty("la ficha de una Empresa eliminada no abre");
    }

    private static List<string> Textos(IEnumerable<IElement> elementos) =>
        elementos.Select(e => e.TextContent.Trim()).ToList();

    private static string SinEspaciosDeMas(string texto) =>
        string.Join(' ', texto.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // ── Identidad ─────────────────────────────────────────────────────────

    [Fact]
    public void La_identidad_dice_Vehiculo_nombre_matricula_copiable_modelo_y_empleador_enlazado()
    {
        var empresaId = Guid.NewGuid();
        var (id, mediador) = CamionGrua(empresaId);
        Registrar(mediador);

        var cut = Renderizar(id);

        var cabecera = cut.Find(".cabecera-identidad");
        cabecera.GetAttribute("data-pieza").Should().Be("cabecera-identidad");
        cabecera.QuerySelector("h1")!.TextContent.Trim().Should().Be("Camión grúa");
        cabecera.TextContent.Should().Contain("Vehículo").And.Contain("Iveco Daily").And.Contain("Empleador:");

        var placa = cabecera.QuerySelector(".vehiculo360-placa button");
        placa.Should().NotBeNull("la matrícula se copia al pulsarla");
        placa!.TextContent.Trim().Should().Be("9012 GHI");
        placa.GetAttribute("aria-label").Should().Be("Copiar la matrícula 9012 GHI");

        var empleador = cabecera.QuerySelector("a.vehiculo360-enlace");
        empleador.Should().NotBeNull();
        empleador!.TextContent.Trim().Should().Be("Montajes Skynet S.L.");
        empleador.GetAttribute("href").Should().Be($"/empresas/{empresaId}");
    }

    [Fact]
    public void La_Empresa_empleadora_con_alias_Subcontrata_tiene_el_enlace_a_su_consulta_contextual()
    {
        var (id, mediador) = CamionGrua(empleadorEsEmpresa: false);
        Registrar(mediador);

        var cut = Renderizar(id);

        var cabecera = cut.Find(".cabecera-identidad");
        cabecera.TextContent.Should().Contain("Montajes Skynet S.L.");
        cabecera.QuerySelector("a.vehiculo360-enlace")!.GetAttribute("href").Should()
            .Be($"/subcontratas/{mediador.Detalles[id]!.SubcontrataId}");
    }

    [Fact]
    public void El_anillo_pinta_el_porcentaje_y_la_fraccion_de_documentos_registrados_al_dia()
    {
        var (id, mediador) = CamionGrua();
        Registrar(mediador);

        var cut = Renderizar(id);

        var anillo = cut.Find(".cabecera-identidad [data-pieza='anillo']");
        anillo.ClassList.Should().Contain("anillo-cumplimiento-cabecera").And.Contain("anillo-cumplimiento-advertencia");
        SinEspaciosDeMas(anillo.QuerySelector(".anillo-cumplimiento-texto")!.TextContent).Should().Be("50% 2 de 4");
        anillo.GetAttribute("aria-label").Should().Be("2 de 4 documentos registrados al día");
    }

    // ── Sin banda de incidencias ──────────────────────────────────────────

    /// <summary>
    /// Decisión de producto del 2026-10-09: la cabecera no repite en una banda lo que la lista ya
    /// dice. Lo que la banda dejaba hacer —abrir el documento vencido, que es donde se renueva—
    /// sigue en la fila de ese documento.
    /// </summary>
    [Fact]
    public async Task Con_documentos_vencidos_no_hay_banda_y_la_fila_del_vencido_abre_su_documento()
    {
        var (id, mediador) = CamionGrua();
        mediador.Documentos[1] = Documento("Seguro", EstadoDocumento.Vencido, Hoy.AddDays(-1));
        Registrar(mediador);
        var itv = mediador.Documentos[0];

        var cut = Renderizar(id);

        cut.FindAll("[data-pieza='banda']").Should().BeEmpty("los vencidos ya se ven en su fila");
        var vencidas = cut.FindAll("[data-pieza='fila'][data-tono='peligro']");
        Textos(vencidas.Select(f => f.QuerySelector(".fila-relacion-nombre")!)).Should().Equal(["ITV", "Seguro"]);

        await vencidas[0].QuerySelector("button.fila-relacion-nombre")!.ClickAsync(new());

        Services.GetRequiredService<ContextWorkspaceService>().FrameActual.Should().Be(
            new WorkspaceFrame(EntidadWorkspace.Documento, itv.Id, "ITV", "informacion"),
            "la fila abre el panel del Documento, que es donde hoy se renueva");
    }

    // ── Documentación ─────────────────────────────────────────────────────

    [Fact]
    public void La_lista_pinta_cada_documento_con_su_vencimiento_y_su_estado_y_el_tinte_canonico()
    {
        var (id, mediador) = CamionGrua();
        Registrar(mediador);

        var cut = Renderizar(id);
        cut.WaitForAssertion(() => cut.FindAll(".lista-relaciones-tarjeta [data-pieza='fila']").Count.Should().Be(4));

        var filas = cut.FindAll(".lista-relaciones-tarjeta [data-pieza='fila']");
        Textos(filas.Select(f => f.QuerySelector(".fila-relacion-nombre")!)).Should().Equal(
            ["ITV", "Seguro", "Ficha técnica", "Permiso de circulación"]);
        filas[0].TextContent.Should().Contain($"Vence: {Hoy.AddDays(-36):dd/MM/yyyy}");
        filas[2].TextContent.Should().Contain("Vence: —");
        filas.Select(f => f.GetAttribute("data-tono")).Should().Equal(["peligro", "advertencia", null, null]);
        filas.Should().OnlyContain(f => f.QuerySelector(".fila-relacion-estado .badge") != null);

        var tarjeta = cut.Find(".lista-relaciones-tarjeta");
        tarjeta.TextContent.Should().Contain("Mostrando 4 de 4")
            .And.Contain("Solo aparecen documentos registrados");
        SinEspaciosDeMas(cut.Find(".pestanas-boton-activa .pestanas-contador").TextContent).Should().Be("4 documentos");
    }

    [Fact]
    public void Si_hay_mas_documentos_de_los_que_se_pintan_el_encabezado_lo_dice()
    {
        var (id, mediador) = CamionGrua();
        mediador.TotalDocumentos = 73;
        Registrar(mediador);

        var cut = Renderizar(id);

        cut.WaitForAssertion(() => cut.Find(".lista-relaciones-tarjeta").TextContent.Should().Contain("Mostrando 4 de 4")
            .And.Contain("Se han cargado 4 de 73 documentos registrados."));
        mediador.Enviadas.OfType<ObtenerDocumentosQuery>().Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new { Ambito = AmbitoAplicacion.Vehiculo, PropietarioId = (Guid?)id, TamanoPagina = 50 });
    }

    [Fact]
    public async Task El_nombre_del_documento_abre_su_panel()
    {
        var (id, mediador) = CamionGrua();
        Registrar(mediador);
        var seguro = mediador.Documentos[1];
        var cut = Renderizar(id);
        cut.WaitForAssertion(() => cut.FindAll(".lista-relaciones-tarjeta [data-pieza='fila']").Count.Should().Be(4));

        await cut.FindAll(".lista-relaciones-tarjeta [data-pieza='fila']")[1].QuerySelector("button.fila-relacion-nombre, .fila-relacion-nombre button, a.fila-relacion-nombre")!
            .ClickAsync(new());

        Services.GetRequiredService<ContextWorkspaceService>().FrameActual.Should().Be(
            new WorkspaceFrame(EntidadWorkspace.Documento, seguro.Id, "Seguro", "informacion"));
    }

    [Fact]
    public void Un_vehiculo_recien_creado_pinta_el_anillo_sin_color_sin_banda_y_la_lista_vacia_con_subir()
    {
        var (id, mediador) = RecienCreado();
        Registrar(mediador);

        var cut = Renderizar(id);
        cut.WaitForAssertion(() => cut.FindAll(".pestanas-panel .estado-vacio").Should().NotBeEmpty());

        var anillo = cut.Find("[data-pieza='anillo']");
        anillo.ClassList.Should().Contain("anillo-cumplimiento-solo-pista");
        anillo.QuerySelectorAll(".anillo-cumplimiento-progreso").Should().BeEmpty("sin documentos solo se dibuja la pista");
        SinEspaciosDeMas(anillo.QuerySelector(".anillo-cumplimiento-texto")!.TextContent).Should().Be("— 0 de 0");
        anillo.GetAttribute("aria-label").Should().Be("Sin documentos registrados");

        cut.FindAll("[data-pieza='banda']").Should().BeEmpty();
        var vacio = cut.Find(".pestanas-panel .estado-vacio");
        vacio.TextContent.Should().Contain("Sin documentos")
            .And.Contain("Todavía no hay documentos registrados para este vehículo.");
        Textos(vacio.QuerySelectorAll("button")).Should().Equal(["Subir documento"]);
        SinEspaciosDeMas(cut.Find(".pestanas-boton-activa .pestanas-contador").TextContent).Should().Be("0 documentos");
    }

    [Fact]
    public void Si_la_lista_falla_se_dice_y_se_ofrece_reintentar_sin_contador_inventado()
    {
        var (id, mediador) = CamionGrua();
        mediador.FallaDocumentos = true;
        Registrar(mediador);

        var cut = Renderizar(id);
        cut.WaitForAssertion(() => cut.FindAll(".pestanas-panel .estado-vacio").Should().NotBeEmpty());

        var error = cut.Find(".pestanas-panel .estado-vacio");
        error.TextContent.Should().Contain("No pudimos cargar los documentos");
        Textos(error.QuerySelectorAll("button")).Should().Equal(["Reintentar"]);
        cut.Find(".pestanas-boton-activa").QuerySelectorAll(".pestanas-contador").Should().BeEmpty(
            "un fallo no se disfraza de «0 documentos»");
    }

    // ── Pestañas y lateral ────────────────────────────────────────────────

    [Fact]
    public void La_pestana_viaja_en_la_URL_y_el_historial_se_monta_para_el_Vehiculo()
    {
        var (id, mediador) = CamionGrua();
        Registrar(mediador);

        var cut = Renderizar(id, "?pestana=historial");

        cut.FindAll(".pestanas-boton").Should().HaveCount(5);
        cut.Find(".pestanas-boton-activa").TextContent.Should().Contain("Historial");
        var historial = cut.FindComponent<Stub<PestanaHistorial>>().Instance.Parameters;
        historial.Get(x => x.EntidadTipo).Should().Be("Vehiculo");
        historial.Get(x => x.EntidadId).Should().Be(id);
    }

    [Fact]
    public void Una_pestana_desconocida_cae_a_Documentacion()
    {
        var (id, mediador) = CamionGrua();
        Registrar(mediador);

        var cut = Renderizar(id, "?pestana=desconocida");

        cut.Find(".pestanas-boton-activa").TextContent.Should().Contain("Documentación");
    }

    [Fact]
    public void El_lateral_reune_nombre_matricula_modelo_y_empleador_y_avisa_de_que_no_se_cambia()
    {
        var (id, mediador) = CamionGrua();
        Registrar(mediador);

        var cut = Renderizar(id);

        var lateral = cut.Find("[data-pieza='lateral']");
        lateral.TextContent.Should().Contain("Información")
            .And.Contain("Camión grúa").And.Contain("9012 GHI").And.Contain("Iveco Daily").And.Contain("Montajes Skynet S.L.")
            .And.Contain("El empleador no se puede cambiar.");
        lateral.QuerySelectorAll("dt").Select(t => t.TextContent.Trim()).Should().ContainInOrder("Nombre", "Matrícula", "Modelo", "Alta", "Empleador");
        lateral.QuerySelectorAll("dd")[3].TextContent.Trim().Should().Be("—", "la fecha de alta aún no viaja en el detalle");
    }

    [Fact]
    public async Task Editar_abre_el_panel_del_Vehiculo_y_al_cerrarlo_la_ficha_se_vuelve_a_leer()
    {
        var (id, mediador) = CamionGrua();
        Registrar(mediador);
        var cut = Renderizar(id);
        cut.WaitForAssertion(() => cut.FindAll(".lista-relaciones-tarjeta [data-pieza='fila']").Count.Should().Be(4));
        var panel = Services.GetRequiredService<ContextWorkspaceService>();

        await cut.Find("[data-pieza='lateral'] button.boton").ClickAsync(new());

        panel.FrameActual.Should().Be(new WorkspaceFrame(EntidadWorkspace.Vehiculo, id, "Camión grúa", "informacion"));
        mediador.Enviadas.OfType<ObtenerVehiculoPorIdQuery>().Should().ContainSingle("abrir el panel no relee la ficha");

        mediador.Detalles[id] = mediador.Detalles[id] with { Nombre = "Camión grúa 2" };
        await cut.InvokeAsync(panel.CerrarAsync);

        cut.WaitForAssertion(() => cut.Find(".cabecera-identidad h1").TextContent.Trim().Should().Be("Camión grúa 2"));
        mediador.Enviadas.OfType<ObtenerDocumentosQuery>().Should().HaveCount(2, "anillo y lista salen de la misma relectura");
    }

    [Fact]
    public async Task Si_al_cerrar_el_panel_el_Vehiculo_ya_no_existe_la_ficha_pinta_FichaNoEncontrada()
    {
        ComponentFactories.AddStub<FichaNoEncontrada>();
        var (id, mediador) = CamionGrua();
        Registrar(mediador);
        var cut = Renderizar(id);
        cut.WaitForAssertion(() => cut.FindAll(".lista-relaciones-tarjeta [data-pieza='fila']").Count.Should().Be(4));
        var panel = Services.GetRequiredService<ContextWorkspaceService>();
        await cut.Find("[data-pieza='lateral'] button.boton").ClickAsync(new());

        mediador.Detalles.Remove(id);
        await cut.InvokeAsync(panel.CerrarAsync);

        cut.WaitForAssertion(() => cut.RutaListaDeFichaNoEncontrada().Should().Be("/vehiculos"));
        cut.FindAll(".cabecera-identidad, [data-pieza='lateral'] button.boton").Should().BeEmpty(
            "una ficha vieja con «Editar» abriría el panel de un Vehículo que ya no se puede ver");
    }

    [Fact]
    public async Task La_franja_cuenta_la_lista_cargada_y_el_estado_viaja_con_la_pestana_sin_reconsultar()
    {
        var (id, mediador) = CamionGrua();
        Registrar(mediador);
        var cut = Renderizar(id);
        var consultas = mediador.Enviadas.Count;
        mediador.Enviadas.OfType<ObtenerDocumentosQuery>().Should().ContainSingle().Which.OrdenarPor
            .Should().Be(ObtenerDocumentosQuery.OrdenPorSeveridad);
        cut.Find(".franja-estado [data-estado=Ficha360Vencido] .franja-estado-recuento").TextContent.Should().Be("1");

        await cut.Find(".franja-estado [data-estado=Ficha360Vencido]").ClickAsync(new());
        cut.FindAll(".lista-relaciones-tarjeta .fila-relacion-nombre").Select(x => x.TextContent.Trim()).Should().Equal("ITV");
        Services.GetRequiredService<NavigationManager>().Uri.Should().Contain("estado=Vencido");
        cut.Find(".franja-estado [data-estado=Ficha360PorVencer] .franja-estado-recuento").TextContent.Should().Be("1");
        await cut.FindAll("[role=tab]").Single(t => t.TextContent.StartsWith("Historial")).ClickAsync(new());
        Services.GetRequiredService<NavigationManager>().Uri.Should().Contain("estado=Vencido").And.Contain("pestana=historial");
        mediador.Enviadas.Should().HaveCount(consultas);
    }

    [Fact]
    public void El_estado_del_enlace_se_adopta_al_entrar_y_al_volver_sin_releer_documentos()
    {
        var (id, mediador) = CamionGrua();
        Registrar(mediador);
        var cut = Renderizar(id, "?estado=PorVencer");
        cut.FindAll(".lista-relaciones-tarjeta .fila-relacion-nombre").Select(x => x.TextContent.Trim()).Should().Equal("Seguro");
        var consultas = mediador.Enviadas.Count;
        Services.GetRequiredService<NavigationManager>().NavigateTo($"vehiculos/{id}?estado=Vencido");
        cut.Render();
        cut.FindAll(".lista-relaciones-tarjeta .fila-relacion-nombre").Select(x => x.TextContent.Trim()).Should().Equal("ITV");
        mediador.Enviadas.Should().HaveCount(consultas);
    }

    [Theory]
    [InlineData("Vencido,PorVencer", 2)]
    [InlineData("desconocido", 4)]
    public void La_URL_de_documentos_admite_estados_CSV_y_descarta_el_invalido(string estado, int filas)
    {
        var (id, mediador) = CamionGrua();
        Registrar(mediador);
        var cut = Renderizar(id, $"?estado={estado}");
        cut.FindAll(".lista-relaciones-tarjeta .fila-relacion-nombre").Should().HaveCount(filas);
    }

    [Fact]
    public async Task Documentos_sin_coincidencias_conserva_el_filtro_y_explica_el_vacio()
    {
        var (id, mediador) = CamionGrua();
        Registrar(mediador);
        var cut = Renderizar(id, "?estado=Pendiente");
        cut.FindAll(".lista-relaciones-tarjeta .fila-relacion-nombre").Should().BeEmpty();
        cut.Find(".franja-estado").Should().NotBeNull();
        cut.Find(".lista-relaciones-pie").TextContent.Should().Contain("Ninguno con ese filtro.");
        await cut.Find(".lista-relaciones-pie button").ClickAsync();
        cut.WaitForAssertion(() => cut.FindAll(".lista-relaciones-tarjeta .fila-relacion-nombre").Count.Should().Be(4));
        new Uri(Services.GetRequiredService<NavigationManager>().Uri).Query.Should().NotContain("estado=");
    }

    [Fact]
    public void Los_recuentos_parciales_declaran_el_universo_de_documentos_cargados()
    {
        var (id, mediador) = CamionGrua();
        mediador.TotalDocumentos = 70;
        Registrar(mediador);
        var cut = Renderizar(id);
        cut.Find("[data-documentos-truncados]").TextContent.Should().Contain("4 de 70")
            .And.Contain("Los recuentos y filtros solo abarcan los documentos cargados.");
    }

    [Theory]
    [InlineData(EstadoDocumento.Vencido, "Gestionar")]
    [InlineData(EstadoDocumento.SinConfirmar, "Gestionar")]
    public async Task La_accion_del_estado_inicia_el_editor_del_documento_correcto(EstadoDocumento estado, string accion)
    {
        var (id, mediador) = CamionGrua();
        var documento = mediador.Documentos[0] with { Estado = estado };
        mediador.Documentos.Clear();
        mediador.Documentos.Add(documento);
        Registrar(mediador);
        var cut = Renderizar(id);
        await cut.Find(".lista-relaciones-tarjeta .fila-relacion-acciones button").ClickAsync(new());
        mediador.Enviadas.OfType<ObtenerDocumentoPorIdQuery>().Should().ContainSingle().Which.Id.Should().Be(documento.Id);
        Services.GetRequiredService<ContextWorkspaceService>().FrameActual.Should().BeNull("la acción no abre solo el panel de lectura");
        cut.Find(".lista-relaciones-tarjeta .fila-relacion-acciones").TextContent.Trim().Should().Be(accion);
    }

    /// <summary>
    /// Regla 8 de LEEME-AUTORIDAD (2026-10-18): la fila de un documento que pide trabajo ofrece una sola acción,
    /// «Gestionar», a quien escribe, en todos los estados (Vigente y Sin caducidad, en tono secundario, regla del 2026-10-18);
    /// Consulta y Cliente no ven acción de escritura en ningún estado.
    /// </summary>
    [Theory]
    [InlineData(Roles.Administrador, EstadoDocumento.Vencido, "Gestionar")]
    [InlineData(Roles.DireccionCae, EstadoDocumento.Faltante, "Gestionar")]
    [InlineData(Roles.CoordinadorCae, EstadoDocumento.SinConfirmar, "Gestionar")]
    [InlineData(Roles.GestorCae, EstadoDocumento.Urgente, "Gestionar")]
    [InlineData(Roles.GestorCae, EstadoDocumento.Proximo, "Gestionar")]
    [InlineData(Roles.GestorCae, EstadoDocumento.Vigente, "Gestionar")]
    [InlineData(Roles.GestorCae, EstadoDocumento.SinCaducidad, "Gestionar")]
    [InlineData(Roles.Consulta, EstadoDocumento.Vencido, null)]
    [InlineData(Roles.Consulta, EstadoDocumento.Proximo, null)]
    [InlineData(Roles.Consulta, EstadoDocumento.Vigente, null)]
    [InlineData(Roles.Cliente, EstadoDocumento.Vencido, null)]
    public void La_fila_del_documento_ofrece_solo_Gestionar_segun_rol_y_estado(string rol, EstadoDocumento estado, string? esperado)
    {
        var (id, mediador) = CamionGrua();
        var documento = mediador.Documentos[0] with { Estado = estado };
        mediador.Documentos.Clear();
        mediador.Documentos.Add(documento);
        Registrar(mediador, rol);
        var cut = Renderizar(id);
        var botones = cut.FindAll(".lista-relaciones-tarjeta .fila-relacion-acciones button").Select(b => b.TextContent.Trim()).ToList();
        if (esperado is null)
            botones.Should().BeEmpty();
        else
        {
            botones.Should().Equal(esperado);
            var discreto = cut.Find(".lista-relaciones-tarjeta .fila-relacion-acciones button").ClassList.Contains("gestionar-discreto");
            discreto.Should().Be(estado is EstadoDocumento.Vigente or EstadoDocumento.SinCaducidad,
                "solo el documento al día lleva «Gestionar» en tono secundario; el resto, en tono normal");
        }
    }

    [Fact]
    public async Task La_fila_del_empleador_en_Ficha_enlaza_su_Empresa_sin_un_porcentaje_inventado()
    {
        var empresaId = Guid.NewGuid();
        var (id, mediador) = CamionGrua(empresaId);
        Registrar(mediador);
        var cut = Renderizar(id);
        await AbrirFicha(cut);
        var fila = cut.Find("[data-caja='empleador'] .fila-relacion");
        fila.TextContent.Should().Contain("Montajes Skynet S.L.").And.Contain("Empresa").And.NotContain("%");
        fila.QuerySelector(".fila-relacion-nombre")!.GetAttribute("href").Should().Be($"/empresas/{empresaId}");
        fila.QuerySelector(".boton-360")!.GetAttribute("href").Should().Be($"/empresas/{empresaId}");
    }

    // ── Carreras y ciclo de vida ──────────────────────────────────────────

    [Fact]
    public async Task La_respuesta_tardia_de_un_Vehiculo_no_pisa_la_ficha_del_siguiente()
    {
        var (lento, mediador) = CamionGrua();
        var (rapido, otro) = RecienCreado();
        mediador.Detalles[rapido] = otro.Detalles[rapido];
        mediador.Compuertas[lento] = new TaskCompletionSource();
        Registrar(mediador);
        Services.GetRequiredService<NavigationManager>().NavigateTo($"vehiculos/{lento}");
        var cut = Render<VehiculoDetalle>(p => p.Add(x => x.VehiculoId, lento));

        cut.Render(p => p.Add(x => x.VehiculoId, rapido));
        cut.WaitForAssertion(() => cut.Find(".cabecera-identidad h1").TextContent.Trim().Should().Be("Furgoneta nueva"));

        mediador.Compuertas[lento].SetResult();
        await cut.InvokeAsync(() => Task.CompletedTask);

        cut.Find(".cabecera-identidad h1").TextContent.Trim().Should().Be("Furgoneta nueva",
            "la respuesta del Vehículo anterior llegó después: se descarta");
        cut.FindAll("[data-pieza='banda']").Should().BeEmpty();
    }

    [Fact]
    public async Task Al_retirar_la_pagina_deja_de_escuchar_al_panel()
    {
        var (id, mediador) = CamionGrua();
        Registrar(mediador);
        var cut = Renderizar(id);
        cut.WaitForAssertion(() => cut.FindAll(".lista-relaciones-tarjeta [data-pieza='fila']").Count.Should().Be(4));
        var panel = Services.GetRequiredService<ContextWorkspaceService>();
        await cut.Find("[data-pieza='lateral'] button.boton").ClickAsync(new());
        var enviadasAntes = mediador.Enviadas.Count;

        cut.Instance.Dispose();
        await panel.CerrarAsync();

        mediador.Enviadas.Should().HaveCount(enviadasAntes, "una página retirada no vuelve a leer nada cuando el panel se cierra");
    }

    [Fact]
    public async Task Tras_guardar_un_documento_nuevo_la_ficha_se_vuelve_a_leer()
    {
        var (id, mediador) = CamionGrua();
        Registrar(mediador);
        var cut = Renderizar(id);
        cut.WaitForAssertion(() => cut.FindAll(".lista-relaciones-tarjeta [data-pieza='fila']").Count.Should().Be(4));

        mediador.Detalles[id] = mediador.Detalles[id] with { DocumentosAlDia = new FraccionCumplimiento(3, 5) };
        mediador.Documentos.Add(Documento("Tarjeta de transporte", EstadoDocumento.Vigente, Hoy.AddDays(300)));
        await cut.InvokeAsync(() => cut.FindComponent<DrawerGestionDocumento>().Instance.OnGuardado.InvokeAsync());

        cut.WaitForAssertion(() => cut.FindAll(".lista-relaciones-tarjeta [data-pieza='fila']").Count.Should().Be(5));
        SinEspaciosDeMas(cut.Find("[data-pieza='anillo'] .anillo-cumplimiento-texto").TextContent).Should().Be("60% 3 de 5");
    }

    [Fact]
    public void Si_el_vencido_no_cabe_en_la_lista_su_encabezado_lo_dice_sin_nombrarlo()
    {
        var (id, mediador) = CamionGrua();
        mediador.Documentos[0] = Documento("ITV", EstadoDocumento.Vigente, Hoy.AddDays(200));
        mediador.TotalDocumentos = 73;
        Registrar(mediador);

        var cut = Renderizar(id);

        cut.WaitForAssertion(() => cut.Find(".lista-relaciones-encabezado [data-vencidos-fuera]").TextContent.Should()
            .Be("Hay documentos vencidos que no caben en esta lista."));
        cut.FindAll("[data-pieza='banda']").Should().BeEmpty();
    }

    // ── Permisos ──────────────────────────────────────────────────────────

    [Fact]
    public void Con_escritura_hay_subir_documento_mas_acciones_y_editar()
    {
        var (id, mediador) = CamionGrua();
        Registrar(mediador);

        var cut = Renderizar(id);

        var cabecera = cut.Find(".cabecera-identidad");
        Textos(cabecera.QuerySelectorAll("button.boton-primario")).Should().Equal(["Subir documento"]);
        cabecera.QuerySelector(".menu-acciones button")!.GetAttribute("aria-label").Should().Be("Más acciones");
        Textos(cut.FindAll("[data-pieza='lateral'] button.boton")).Should().Equal(["Editar →", "Editar →"], "Información y Nota interna");
        cut.FindComponents<DrawerGestionDocumento>().Should().ContainSingle();
    }

    [Fact]
    public void En_Consulta_desaparece_la_escritura()
    {
        var (id, mediador) = CamionGrua();
        Registrar(mediador, Roles.Consulta);

        var cut = Renderizar(id);
        cut.WaitForAssertion(() => cut.FindAll(".lista-relaciones-tarjeta [data-pieza='fila']").Count.Should().Be(4));

        var cabecera = cut.Find(".cabecera-identidad");
        cabecera.QuerySelectorAll("button.boton, .menu-acciones").Should().BeEmpty("subir y editar son escritura");
        cabecera.QuerySelector(".vehiculo360-placa button").Should().NotBeNull("copiar la matrícula no es escritura");
        cut.FindAll("[data-pieza='lateral'] button.boton").Should().BeEmpty();
        cut.FindAll(".lista-relaciones-tarjeta .fila-relacion-acciones button").Should().BeEmpty();
        mediador.Enviadas.OfType<ObtenerDocumentoPorIdQuery>().Should().BeEmpty();
        cut.FindComponents<DrawerGestionDocumento>().Should().BeEmpty();
    }

    // ── Error ─────────────────────────────────────────────────────────────

    [Fact]
    public void Fuera_de_alcance_o_inexistente_se_ven_igual_y_no_se_piden_sus_documentos()
    {
        ComponentFactories.AddStub<FichaNoEncontrada>();
        var mediador = Registrar(new MediatorFalso());

        var id = Guid.NewGuid();
        Services.GetRequiredService<NavigationManager>().NavigateTo($"vehiculos/{id}");
        var cut = Render<VehiculoDetalle>(p => p.Add(x => x.VehiculoId, id));
        cut.WaitForAssertion(() => cut.RutaListaDeFichaNoEncontrada().Should().Be("/vehiculos"));
        cut.Markup.Should().NotContain("Reintentar");
        cut.FindAll(".cabecera-identidad, [data-pieza='banda'], .pestanas").Should().BeEmpty();
        mediador.Enviadas.OfType<ObtenerDocumentosQuery>().Should().BeEmpty(
            "sin detalle no hay ficha: pedir los documentos sería preguntar por un vehículo que no se puede ver");
    }

    // ── Nota interna ──────────────────────────────────────────────────────

    private const string NotaGuardada = "Aparca en la nave 2. Las llaves las tiene Leire.";

    private static (Guid Id, MediatorFalso Mediador) CamionGruaConNota(string? notas = NotaGuardada, bool notaInternaVisible = true)
    {
        var (id, mediador) = CamionGrua();
        mediador.Detalles[id] = mediador.Detalles[id] with { Notas = notas, NotaInternaVisible = notaInternaVisible };
        return (id, mediador);
    }

    private static IElement? TarjetaNota(IRenderedComponent<VehiculoDetalle> cut) =>
        cut.FindAll("[data-pieza=nota-interna]").SingleOrDefault();

    /// <summary>El editor es el único diálogo abierto con ese título: el drawer de documentos está cerrado.</summary>
    private static IElement EditorNota(IRenderedComponent<VehiculoDetalle> cut) =>
        cut.FindAll("[role=dialog]").Single(d => d.QuerySelector("h2")?.TextContent.Trim() == "Nota interna");

    private static bool EditorNotaAbierto(IRenderedComponent<VehiculoDetalle> cut) =>
        cut.FindAll("[role=dialog]").Any(d => d.QuerySelector("h2")?.TextContent.Trim() == "Nota interna");

    private static async Task<IRenderedComponent<VehiculoDetalle>> AbrirEditorNotaAsync(IRenderedComponent<VehiculoDetalle> cut)
    {
        await TarjetaNota(cut)!.QuerySelectorAll("button").Single(b => b.TextContent.Trim() == "Editar →").ClickAsync();
        cut.WaitForAssertion(() => EditorNotaAbierto(cut).Should().BeTrue());
        return cut;
    }

    [Fact]
    public void El_equipo_ve_la_nota_interna_al_final_del_lateral_con_su_pie()
    {
        var (id, mediador) = CamionGruaConNota();
        Registrar(mediador);

        var cut = Renderizar(id);

        var tarjeta = TarjetaNota(cut);
        tarjeta.Should().NotBeNull();
        tarjeta!.QuerySelector(".tarjeta-titulo")!.TextContent.Trim().Should().Be("Nota interna");
        tarjeta.TextContent.Should().Contain(NotaGuardada).And.Contain("No la ve el Cliente.");
        tarjeta.TextContent.Should().NotContain("Sin nota interna.");
        cut.Find(".cuerpo-con-lateral-lateral").LastElementChild!.GetAttribute("data-pieza")
            .Should().Be("nota-interna", "la nota cierra el lateral, tras «Información»");
    }

    [Fact]
    public void Sin_nota_el_equipo_ve_la_tarjeta_con_su_vacio()
    {
        var (id, mediador) = CamionGruaConNota(notas: null);
        Registrar(mediador);

        var cut = Renderizar(id);

        TarjetaNota(cut)!.TextContent.Should().Contain("Sin nota interna.").And.Contain("No la ve el Cliente.");
    }

    /// <summary>
    /// Si el servidor responde <c>NotaInternaVisible = false</c>, la página no pinta la tarjeta, ni siquiera vacía:
    /// «Sin nota interna.» ya diría que existe una nota del equipo.
    /// </summary>
    [Fact]
    public void Si_el_servidor_dice_que_no_es_visible_la_pagina_no_pinta_la_tarjeta_ni_vacia()
    {
        var (id, mediador) = CamionGruaConNota(notas: null, notaInternaVisible: false);
        Registrar(mediador);

        var cut = Renderizar(id);

        TarjetaNota(cut).Should().BeNull();
        cut.Markup.Should().NotContain("Nota interna").And.NotContain("No la ve el Cliente.");
    }

    [Fact]
    public void Consulta_lee_la_nota_pero_no_se_le_ofrece_editarla()
    {
        var (id, mediador) = CamionGruaConNota();
        Registrar(mediador, Roles.Consulta);

        var cut = Renderizar(id);

        var tarjeta = TarjetaNota(cut);
        tarjeta!.TextContent.Should().Contain(NotaGuardada);
        tarjeta.QuerySelectorAll("button").Should().BeEmpty();
    }

    [Fact]
    public async Task Editar_abre_el_editor_con_la_nota_actual_y_guardar_manda_solo_la_nota_con_la_version_leida()
    {
        var (id, mediador) = CamionGruaConNota();
        var versionLeida = mediador.Detalles[id].Version;
        var versionNueva = Guid.NewGuid();
        mediador.DetalleTrasGuardarNota = mediador.Detalles[id] with { Notas = "Ahora aparca fuera.", Version = versionNueva };
        Registrar(mediador);
        var cut = await AbrirEditorNotaAsync(Renderizar(id));

        var campo = EditorNota(cut).QuerySelector("textarea")!;
        campo.TextContent.Should().Be(NotaGuardada);
        await campo.InputAsync("Ahora aparca fuera.");
        await EditorNota(cut).QuerySelector(".drawer-pie .boton-primario")!.ClickAsync();

        cut.WaitForAssertion(() => EditorNotaAbierto(cut).Should().BeFalse());
        mediador.Enviadas.OfType<GuardarNotaInternaVehiculoCommand>().Should().ContainSingle()
            .Which.Should().Be(new GuardarNotaInternaVehiculoCommand(id, "Ahora aparca fuera.", versionLeida));
        // La ficha se relee: la tarjeta enseña lo guardado y la siguiente orden lleva la versión nueva.
        TarjetaNota(cut)!.TextContent.Should().Contain("Ahora aparca fuera.").And.NotContain(NotaGuardada);
        await AbrirEditorNotaAsync(cut);
        await EditorNota(cut).QuerySelector("textarea")!.InputAsync("Otra vez.");
        await EditorNota(cut).QuerySelector(".drawer-pie .boton-primario")!.ClickAsync();
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<GuardarNotaInternaVehiculoCommand>().Should().HaveCount(2));
        mediador.Enviadas.OfType<GuardarNotaInternaVehiculoCommand>().Last().Version.Should().Be(versionNueva);
    }

    [Fact]
    public async Task Si_el_servidor_rechaza_la_nota_el_editor_sigue_abierto_con_el_motivo_y_lo_escrito()
    {
        var rechazo = Error.Crear("Vehiculo.NotaRechazada", "La nota no se puede guardar ahora.");
        var (id, mediador) = CamionGruaConNota();
        mediador.ResultadoNota = Result.Fallo(rechazo);
        Registrar(mediador);
        var cut = await AbrirEditorNotaAsync(Renderizar(id));

        await EditorNota(cut).QuerySelector("textarea")!.InputAsync("Lo mío.");
        await EditorNota(cut).QuerySelector(".drawer-pie .boton-primario")!.ClickAsync();

        cut.WaitForAssertion(() => EditorNota(cut).QuerySelector(".drawer-aviso")!.TextContent.Should().Contain(rechazo.Mensaje));
        mediador.Enviadas.OfType<GuardarNotaInternaVehiculoCommand>().Should().ContainSingle();
        TarjetaNota(cut)!.TextContent.Should().Contain(NotaGuardada, "lo rechazado no se da por guardado");
    }

    /// <summary>
    /// Tras un conflicto el editor se cierra, la cabecera se relee (la tarjeta enseña la nota de la otra persona) y el
    /// texto propio queda como borrador: el usuario lo ve sobre la nota nueva antes de reaplicarlo.
    /// </summary>
    [Fact]
    public async Task Tras_un_conflicto_el_editor_se_cierra_y_la_nota_de_la_otra_persona_se_ve_antes_de_reaplicar()
    {
        var (id, mediador) = CamionGruaConNota();
        mediador.ResultadoNota = Result.Fallo(Error.Crear(ConcurrenciaOptimista.CodigoConflicto, "Otra persona modificó este vehículo mientras lo editabas."));
        Registrar(mediador);
        var cut = await AbrirEditorNotaAsync(Renderizar(id));
        // Lo que otra persona guardó entre medias: es lo que la ficha encontrará al releer.
        mediador.Detalles[id] = mediador.Detalles[id] with { Notas = "La de otra persona.", Version = Guid.NewGuid() };

        await EditorNota(cut).QuerySelector("textarea")!.InputAsync("Lo mío.");
        await EditorNota(cut).QuerySelector(".drawer-pie .boton-primario")!.ClickAsync();

        cut.WaitForAssertion(() => TarjetaNota(cut)!.TextContent.Should().Contain("La de otra persona."));
        cut.WaitForAssertion(() => EditorNotaAbierto(cut).Should().BeFalse());
        // Un único envío: la ficha no reenvía con la versión nueva sin que el usuario vea la nota de esa persona.
        mediador.Enviadas.OfType<GuardarNotaInternaVehiculoCommand>().Should().HaveCount(1);

        // El borrador propio sobrevive al conflicto: el usuario lo reaplica sobre la nota nueva, no se pierde.
        await AbrirEditorNotaAsync(cut);
        EditorNota(cut).QuerySelector("textarea")!.TextContent.Should().Be("Lo mío.");
    }

    /// <summary>
    /// Con el editor abierto, cerrar el panel del Vehículo relee la ficha y puede traer la versión de otra persona. El
    /// guardado manda la versión que había al abrir el editor, no la recién leída: así el servidor responde conflicto
    /// en vez de dejar pisar una nota que quien edita no ha visto.
    /// </summary>
    [Fact]
    public async Task Guardar_manda_la_version_de_cuando_se_abrio_el_editor_aunque_la_ficha_se_haya_releido_despues()
    {
        var (id, mediador) = CamionGruaConNota();
        var versionAlAbrir = mediador.Detalles[id].Version;
        Registrar(mediador);
        var cut = Renderizar(id);
        var panel = Services.GetRequiredService<ContextWorkspaceService>();
        await cut.InvokeAsync(() => panel.AbrirAsync(EntidadWorkspace.Vehiculo, id, "Camión grúa", "informacion"));
        await AbrirEditorNotaAsync(cut);

        var versionDeOtraPersona = Guid.NewGuid();
        mediador.Detalles[id] = mediador.Detalles[id] with { Notas = "La de otra persona.", Version = versionDeOtraPersona };
        await cut.InvokeAsync(panel.CerrarAsync);
        cut.WaitForAssertion(() => TarjetaNota(cut)!.TextContent.Should().Contain("La de otra persona."));

        await EditorNota(cut).QuerySelector("textarea")!.InputAsync("Lo mío.");
        await EditorNota(cut).QuerySelector(".drawer-pie .boton-primario")!.ClickAsync();

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<GuardarNotaInternaVehiculoCommand>().Should().ContainSingle());
        mediador.Enviadas.OfType<GuardarNotaInternaVehiculoCommand>().Single().Version
            .Should().Be(versionAlAbrir).And.NotBe(versionDeOtraPersona);
    }

    /// <summary>La nota demasiado larga la rechaza el validador del servidor (ValidationBehavior lanza): el motivo va al campo.</summary>
    [Fact]
    public async Task Si_el_validador_rechaza_la_nota_el_motivo_se_ve_en_el_campo_y_el_editor_sigue_abierto()
    {
        const string motivo = "La nota interna no puede superar 2000 caracteres.";
        var (id, mediador) = CamionGruaConNota();
        mediador.ExcepcionAlGuardarNota = new FluentValidation.ValidationException(
            [new FluentValidation.Results.ValidationFailure(nameof(GuardarNotaInternaVehiculoCommand.Notas), motivo)]);
        Registrar(mediador);
        var cut = await AbrirEditorNotaAsync(Renderizar(id));

        await EditorNota(cut).QuerySelector("textarea")!.InputAsync("Demasiado larga.");
        await EditorNota(cut).QuerySelector(".drawer-pie .boton-primario")!.ClickAsync();

        cut.WaitForAssertion(() => EditorNota(cut).QuerySelector(".campo-mensaje-error")!.TextContent.Should().Be(motivo));
        EditorNota(cut).QuerySelectorAll(".drawer-aviso").Should().BeEmpty("el error es del campo, no del formulario");
    }

    [Fact]
    public async Task Cancelar_con_la_nota_cambiada_pregunta_antes_de_descartar_y_sin_cambios_cierra()
    {
        var (id, mediador) = CamionGruaConNota();
        Registrar(mediador);
        var cut = await AbrirEditorNotaAsync(Renderizar(id));

        await EditorNota(cut).QuerySelector(".drawer-pie .boton-secundario")!.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        cut.WaitForAssertion(() => EditorNotaAbierto(cut).Should().BeFalse("sin cambios no hay nada que preguntar"));

        await AbrirEditorNotaAsync(cut);
        await EditorNota(cut).QuerySelector("textarea")!.InputAsync("A medio escribir.");
        await EditorNota(cut).QuerySelector(".drawer-pie .boton-secundario")!.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        cut.WaitForAssertion(() => cut.FindAll("button").Any(b => b.TextContent.Trim() == "Descartar cambios").Should().BeTrue());
        EditorNotaAbierto(cut).Should().BeTrue();
        mediador.Enviadas.Should().NotContain(p => p is GuardarNotaInternaVehiculoCommand);
    }
}
