using CaeManager.Web.Components.Layout;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentos;
using CaeManager.Application.Subcontratas.Queries.ObtenerCentrosConCumplimientoDeSubcontrata;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Asignaciones.Queries.ObtenerAsignacionesDocumentacionPorCentro;
using CaeManager.Application.Centros;
using CaeManager.Application.Clientes.Queries.ObtenerClientesParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Subcontratas.Commands.ActualizarVerificacionExterna;
using CaeManager.Application.Subcontratas.Commands.CambiarNivelServicioSubcontrata;
using CaeManager.Application.Subcontratas.Commands.RestaurarVerificacionExterna;
using Microsoft.AspNetCore.Components.Forms;
using CaeManager.Application.Subcontratas.Commands.EliminarSubcontrata;
using CaeManager.Application.Subcontratas.Commands.EliminarVerificacionExterna;
using CaeManager.Application.Subcontratas.Commands.RegistrarVerificacionExterna;
using CaeManager.Application.Subcontratas.Commands.RestaurarSubcontrata;
using CaeManager.Application.Subcontratas.Commands.GuardarNotaInternaSubcontrata;
using CaeManager.Application.Subcontratas.Queries.ObtenerCentrosConActividadDeSubcontrata;
using CaeManager.Application.Subcontratas.Queries.ObtenerCredencialAccesoSubcontrata;
using CaeManager.Application.Subcontratas.Queries.ObtenerCumplimientoSubcontrata;
using CaeManager.Application.Subcontratas.Queries.ObtenerSubcontrataPorId;
using CaeManager.Application.Subcontratas.Queries.ObtenerSupervisionSubcontrata;
using CaeManager.Application.Subcontratas.Queries.ObtenerTrabajadoresDocumentacionPorSubcontrata;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector;
using CaeManager.Application.Usuarios.Queries.ObtenerDobleFactorPropio;
using CaeManager.Application.Vehiculos.Queries.ObtenerVehiculos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Subcontratas;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Documentos;
using CaeManager.Web.Features.Documentos.Components;
using CaeManager.Web.Features.Subcontratas.Components;
using CaeManager.Web.Features.Subcontratas.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Web.Tests;

/// <summary>
/// Subcontrata 360, la página (<see cref="SubcontrataDetalle"/>, <c>/subcontratas/{id}</c>) contra su mockup
/// «Subcontrata 360 página TALVEG», primer incremento. Prueban efectos: qué se ve, qué consultas y órdenes salen
/// y a dónde se navega. bUnit no evalúa CSS, así que ninguno afirma un estilo.
///
/// <para>
/// Lo que aquí se prueba de los roles es lo que la página OFRECE. Quién puede registrar, cambiar de nivel,
/// eliminar o leer credenciales lo deciden los behaviors de Application, que tienen sus propios tests: el
/// mediador falso no los ejecuta.
/// </para>
/// </summary>
public class Subcontrata360PaginaTests : BunitContext
{
    [Fact]
    public async Task El_dni_de_la_fila_se_copia_con_confirmacion_sin_abrir_la_ficha()
    {
        Montar();
        var cut = Renderizar();
        var copiar = cut.FindComponents<BotonCopiar>().First(c => c.Instance.Valor == "12345678Z");
        copiar.Instance.EnLinea.Should().BeTrue();
        copiar.Instance.ConfirmarConIcono.Should().BeTrue();
        var destino = Navegacion.Uri;
        await copiar.Find("button").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        Services.GetRequiredService<ToastService>().Mensajes.Should()
            .Contain(t => t.Mensaje == "DNI 12345678Z copiado al portapapeles");
        copiar.FindAll(".boton-copiar-confirmacion").Should().ContainSingle();
        Navegacion.Uri.Should().Be(destino);
    }
    public Subcontrata360PaginaTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        ComponentFactories.AddStub<PestanaAgendaContactos>();
        ComponentFactories.AddStub<PestanaHistorial>();
        // Formulario POST con antiforgery: tiene sus propios tests.
        ComponentFactories.AddStub<CaeManager.Web.Components.Layout.EnlaceProfundoOtraEmpresa>();
    }

    private sealed class MediatorFalso : IMediator
    {
        public SubcontrataDetalleDto? Detalle { get; set; }
        public List<ClienteSelectorDto> ClientesDelSelector { get; } = [];
        public FraccionCumplimiento? Cumplimiento { get; set; }
        public List<TrabajadorDocumentacionSubcontrataDto> Trabajadores { get; set; } = [];
        public SupervisionSubcontrataDto Supervision { get; set; } = new([], []);
        public List<CentroConActividadDto> Centros { get; set; } = [];
        public IReadOnlyList<CentroCumplimientoSubcontrataDto>? CentrosConCumplimiento { get; set; }
        public CredencialAccesoSubcontrataDto? Credencial { get; set; }
        public bool DobleFactor { get; set; } = true;
        public bool FallaElCumplimiento { get; set; }
        public bool FallaGestion { get; set; }
        public bool FallaLaSupervision { get; set; }
        public List<DocumentoListaDto> DocumentosGestion { get; } = [];
        public List<TipoDocumentoListaDto> TiposCatalogo { get; } = [];
        public Dictionary<Guid, Task<ResultadoPaginado<DocumentoListaDto>>> GestionPendiente { get; } = [];
        public Dictionary<Guid, SubcontrataDetalleDto> DetallesPorId { get; } = [];

        /// <summary>Token que devuelve la edición de una verificación, y si el servidor responde con conflicto de concurrencia.</summary>
        public Guid VersionGuardada { get; } = Guid.NewGuid();
        public bool ConflictoVerificacion { get; set; }
        public Result ResultadoRegistrarVerificacion { get; set; } = Result.Exito();

        /// <summary>Lo que responde el servidor a «Guardar» de la nota, y la ficha que entrega la relectura posterior.</summary>
        public Result ResultadoNota { get; set; } = Result.Exito();
        public SubcontrataDetalleDto? DetalleTrasGuardarNota { get; set; }
        public Exception? ExcepcionAlGuardarNota { get; set; }

        public ListaSegura<object> Enviadas { get; } = [];

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);
            if (request is ObtenerDocumentosQuery q && q.PropietarioId is { } propietario && GestionPendiente.TryGetValue(propietario, out var pendiente))
                return (TResponse)(object)await pendiente;
            if (request is ObtenerDocumentosQuery && FallaGestion) throw new InvalidOperationException("fallo de lectura");
            if (request is ObtenerSupervisionSubcontrataQuery && FallaLaSupervision) throw new InvalidOperationException("fallo de lectura de la supervisión");
            if (request is CambiarNivelServicioSubcontrataCommand nivel && Detalle is not null)
                Detalle = Detalle with { NivelServicio = nivel.NivelServicio };
            if (FallaElCumplimiento && request is ObtenerCumplimientoSubcontrataQuery)
                throw new InvalidOperationException("fallo transitorio");
            if (request is GuardarNotaInternaSubcontrataCommand && ExcepcionAlGuardarNota is { } excepcion)
                throw excepcion;
            if (request is GuardarNotaInternaSubcontrataCommand && ResultadoNota.EsExitoso && DetalleTrasGuardarNota is not null)
                Detalle = DetalleTrasGuardarNota;
            return (TResponse)Responder(request)!;
        }

        private object? Responder(object request) => request switch
        {
            ObtenerSubcontrataPorIdQuery q when DetallesPorId.TryGetValue(q.Id, out var propia) => propia,
            ObtenerSubcontrataPorIdQuery => Detalle,
            ObtenerDocumentosQuery q => new ResultadoPaginado<DocumentoListaDto>(DocumentosGestion.Skip((q.Pagina - 1) * q.TamanoPagina).Take(q.TamanoPagina).ToList(), DocumentosGestion.Count, q.Pagina, q.TamanoPagina),
            ObtenerCumplimientoSubcontrataQuery => Cumplimiento,
            ObtenerClientesParaSelectorQuery => (IReadOnlyList<ClienteSelectorDto>)ClientesDelSelector,
            // Los catálogos del formulario de documento al abrirlo desde una subfila.
            ObtenerTrabajadoresParaSelectorQuery => (IReadOnlyList<TrabajadorSelectorDto>)[],
            ObtenerTiposDocumentoQuery q => (IReadOnlyList<TipoDocumentoListaDto>)TiposCatalogo.Where(t => q.AmbitoAplicacion is null || t.AmbitoAplicacion == q.AmbitoAplicacion).ToList(),
            ObtenerTrabajadoresDocumentacionPorSubcontrataQuery => (IReadOnlyList<TrabajadorDocumentacionSubcontrataDto>)Trabajadores,
            ObtenerSupervisionSubcontrataQuery => Supervision,
            ObtenerCentrosConCumplimientoDeSubcontrataQuery => CentrosConCumplimiento ?? Centros.Select(c => new CentroCumplimientoSubcontrataDto(c, FraccionCumplimiento.SinRequisitos, null)).ToList(),
            ObtenerCentrosConActividadDeSubcontrataQuery => (IReadOnlyList<CentroConActividadDto>)Centros,
            ObtenerVehiculosQuery q => new ResultadoPaginado<VehiculoListaDto>([], 0, q.Pagina, q.TamanoPagina),
            ObtenerDobleFactorPropioQuery => DobleFactor,
            ObtenerCredencialAccesoSubcontrataQuery => Credencial,
            CambiarNivelServicioSubcontrataCommand or EliminarSubcontrataCommand or RestaurarSubcontrataCommand
                or EliminarVerificacionExternaSubcontrataCommand
                or RestaurarVerificacionExternaSubcontrataCommand => Result.Exito(),
            RegistrarVerificacionExternaSubcontrataCommand => ResultadoRegistrarVerificacion,
            ActualizarVerificacionExternaSubcontrataCommand => ConflictoVerificacion ? Result.Fallo<Guid>(Error.Crear(ConcurrenciaOptimista.CodigoConflicto, "Otra persona modificó esta verificación mientras lo editabas.")) : Result.Exito(VersionGuardada),
            GuardarNotaInternaSubcontrataCommand => ResultadoNota,
            _ => throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}.")
        };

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

    /// <summary>La página monta DrawerGestionDocumento, que los inyecta; cerrado, nadie los toca.</summary>
    private sealed class AlmacenArchivosQueNadieDebeTocar : IFileStorageService
    {
        private static Exception NoDeberia() => new NotSupportedException("Con el drawer cerrado no se abre ningún archivo.");

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) => throw NoDeberia();
        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) => throw NoDeberia();
        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) => throw NoDeberia();
    }

    private sealed class ConversorQueNadieDebeTocar : IConversorWordPdfService
    {
        public Task<byte[]> ConvertirAPdfAsync(byte[] contenidoDocx, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Con el drawer cerrado no se convierte nada.");
    }

    [Fact]
    public void La_Ficha_existe_siempre_con_la_cadena_y_se_conservan_las_ocho_pestanas_de_Supervisada()
    {
        Montar();
        var cut = Renderizar();
        cut.FindAll("[role=tab]").Select(t => System.Text.RegularExpressions.Regex.Match(t.TextContent.Trim(), "^(Trabajadores|Documentación|Plataformas|Centros|Vehículos|Agenda|Ficha|Historial)").Value)
            .Should().Equal("Trabajadores", "Documentación", "Plataformas", "Centros", "Vehículos", "Agenda", "Ficha", "Historial");
        cut.Markup.Should().NotContain("Cadena de subcontratación");
    }

    /// <summary>
    /// Un dato opcional sin valor no se pinta —ni su etiqueta ni un «—»— ni en la cabecera ni en la tarjeta de información del lateral.
    /// Hasta ahora solo lo cubrían los tests del panel; esta es la página.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void El_CIF_y_Contratada_por_vacios_no_se_pintan_en_la_cabecera_ni_en_el_lateral(string? cif)
    {
        Montar(ajustar: m => m.Detalle = Detalle() with { Cif = cif, EmpresaIds = [] });

        var cut = Renderizar();

        var cabecera = cut.Find(".cabecera-identidad-datos").TextContent;
        var lateral = cut.Find(".cuerpo-con-lateral-lateral").TextContent;
        cabecera.Should().NotContain("CIF").And.NotContain("Contratada por");
        lateral.Should().NotContain("Identificación fiscal").And.NotContain("Contratada por");
        // La tarjeta sigue viva con lo que sí se tiene.
        lateral.Should().Contain("Razón social").And.Contain("Alta");
    }

    [Fact]
    public void El_Usuario_de_Cliente_ve_los_nombres_de_las_Empresas_propias_contratantes_en_la_ficha()
    {
        var contratante = Guid.NewGuid();
        Montar(rol: Roles.Cliente, ajustar: m => m.Detalle = Detalle() with
        {
            EmpresaIds = [contratante],
            NombresEmpresasPropias = new Dictionary<Guid, string> { [contratante] = "Montajes Ebro S.L." }
        });

        var cut = Renderizar("?pestana=ficha");

        var cabecera = cut.Find(".cabecera-identidad-datos").TextContent;
        cabecera.Should().Contain("CIF").And.Contain("B70005204").And.Contain("Contratada por").And.Contain("Montajes Ebro S.L.");
        cut.Find(".cuerpo-con-lateral-lateral").TextContent.Should().Contain("Identificación fiscal").And.Contain("Contratada por");
        cut.FindAll(".dato-rejilla").Should().Contain(d => d.TextContent.Contains("Contratada por") &&
            d.TextContent.Contains("Montajes Ebro S.L."));
    }

    [Fact]
    public void La_URL_ficha_abre_la_Ficha_con_la_caja_de_cadena()
    {
        Montar();
        var cut = Renderizar("?pestana=ficha");
        cut.FindAll("[role=tab][aria-selected=true]").Should().ContainSingle().Which.TextContent.Should().StartWith("Ficha");
        cut.Markup.Should().Contain("Cadena de subcontratación");
    }

    [Fact]
    public void Centros_muestra_la_fraccion_contextual_sin_cambiar_el_anillo_global()
    {
        var mediador = Montar();
        mediador.Cumplimiento = new FraccionCumplimiento(3, 4);
        mediador.CentrosConCumplimiento = [new(new(CentroId, "Centro Norte", "Cliente Norte", 2), new(1, 2), EstadoDocumento.Faltante)];
        var cut = Renderizar("?pestana=centros");
        cut.FindComponent<FilaRelacion>().Markup.Should().Contain("50%").And.Contain("1 de 2 al día");
        cut.FindComponent<FilaRelacion>().Instance.Tono.Should().Be(TonoFila.Peligro);
        cut.FindComponent<AnilloCumplimiento>().Instance.Porcentaje.Should().Be(75);
        cut.Markup.Should().Contain("Documentación de sus Trabajadores exigida en cada Centro");
        mediador.Enviadas.OfType<ObtenerCentrosConCumplimientoDeSubcontrataQuery>().Should().ContainSingle().Which.Id.Should().Be(SubcontrataId);
    }

    // ── Montaje ───────────────────────────────────────────────────────────

    private static readonly Guid SubcontrataId = Guid.NewGuid();
    private static readonly Guid Version = Guid.NewGuid();
    private static readonly Guid CentroId = Guid.NewGuid();

    private static SubcontrataDetalleDto Detalle(
        NivelServicioSubcontrata nivel = NivelServicioSubcontrata.Supervisada, Guid? id = null, string? notas = null, bool notaInternaVisible = true) =>
        new(id ?? SubcontrataId, "Transportes Terminator S.L.", "B70005204", new DateTime(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc), [], [], Version, nivel,
            notas, notaInternaVisible);

    private static TrabajadorDocumentacionSubcontrataDto Trabajador(string nombre, EstadoDocumento peor, params DocumentoRequeridoDto[] documentos) =>
        new(Guid.NewGuid(), nombre, "12345678Z", peor, documentos,
            new FraccionCumplimiento(documentos.Count(d => d.Estado is EstadoDocumento.Vigente or EstadoDocumento.SinCaducidad), documentos.Length));

    private static DocumentoRequeridoDto Documento(string tipo, EstadoDocumento estado, DateOnly? vence = null) =>
        new(estado == EstadoDocumento.Faltante ? null : Guid.NewGuid(), Guid.NewGuid(), tipo, estado, vence);

    /// <summary>En desorden a propósito: la página tiene que ordenar del peor estado al mejor.</summary>
    private static List<TrabajadorDocumentacionSubcontrataDto> Plantilla() =>
    [
        Trabajador("Vera Vigente", EstadoDocumento.Vigente, Documento("Contrato de trabajo", EstadoDocumento.SinCaducidad)),
        Trabajador("Pablo Próximo", EstadoDocumento.Proximo, Documento("Formación Art. 19", EstadoDocumento.Proximo, new DateOnly(2026, 12, 1))),
        Trabajador("Fabio Faltante", EstadoDocumento.Faltante, Documento("Aptitud médica", EstadoDocumento.Faltante)),
        Trabajador("Úrsula Urgente", EstadoDocumento.Urgente, Documento("Aptitud médica", EstadoDocumento.Urgente, new DateOnly(2026, 10, 12))),
        Trabajador("Víctor Vencido", EstadoDocumento.Vencido, Documento("Aptitud médica", EstadoDocumento.Vencido, new DateOnly(2026, 9, 1))),
    ];

    private static SupervisionSubcontrataDto Supervision() => new(
        [
            new SupervisionCentroDto(CentroId, "Almacén Vigo", "Cyberdyne Ibérica S.A.",
            [
                new SupervisionTipoDto(Guid.NewGuid(), "Formación Art. 19", Exigido: true, EstadoSupervision.SinVerificar, null),
                new SupervisionTipoDto(Guid.NewGuid(), "Aptitud médica", Exigido: true, EstadoSupervision.Vigente,
                    new UltimaVerificacionDto(Guid.NewGuid(), new DateOnly(2026, 9, 20), ResultadoVerificacionExterna.Valido, new DateOnly(2027, 9, 20), null, true, "captura.png", Guid.NewGuid())),
                new SupervisionTipoDto(Guid.NewGuid(), "Seguro de vida", Exigido: false, EstadoSupervision.SinVerificar, null),
            ])
        ],
        [new CentroSeleccionableDto(CentroId, "Almacén Vigo", "Cyberdyne Ibérica S.A.")]);

    private MediatorFalso Montar(string rol = Roles.GestorCae, Action<MediatorFalso>? ajustar = null)
    {
        var mediador = new MediatorFalso
        {
            Detalle = Detalle(),
            Cumplimiento = new FraccionCumplimiento(29, 38),
            Trabajadores = Plantilla(),
            Supervision = Supervision(),
            Centros = [new CentroConActividadDto(CentroId, "Almacén Vigo", "Cyberdyne Ibérica S.A.", 3)],
            Credencial = new CredencialAccesoSubcontrataDto("https://portal.example", null, "terminator", "secreta", null),
        };
        ajustar?.Invoke(mediador);
        this.ConRolDeEscritura(rol);
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddLocalization();
        Services.AddScoped<IFileStorageService, AlmacenArchivosQueNadieDebeTocar>();
        Services.AddScoped<IConversorWordPdfService, ConversorQueNadieDebeTocar>();
        Services.AddScoped<ITenantActual>(_ => new SeleccionEmpresaGestionadaDePrueba());
        Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        SetRendererInfo(new RendererInfo("Server", isInteractive: true));
        return mediador;
    }

    private IRenderedComponent<SubcontrataDetalle> Renderizar(string consulta = "")
    {
        Navegacion.NavigateTo($"subcontratas/{SubcontrataId}{consulta}");
        var cut = Render<SubcontrataDetalle>(p => p.Add(x => x.SubcontrataId, SubcontrataId));
        cut.WaitForAssertion(() => cut.FindAll("[aria-busy=true]").Should().BeEmpty());
        return cut;
    }

    private NavigationManager Navegacion => Services.GetRequiredService<NavigationManager>();

    /// <summary>Plataformas arranca con «Solo incidencias»; los tests de lista completa eligen «Todo».</summary>
    private static void MostrarTodoPlataformas(IRenderedComponent<SubcontrataDetalle> cut) =>
        cut.FindAll("button.subcontrata360-filtro")[1].Click();

    private static IElement Boton(IRenderedComponent<SubcontrataDetalle> cut, string texto) =>
        cut.FindAll("button").First(b => b.TextContent.Trim() == texto);

    private static bool HayBoton(IRenderedComponent<SubcontrataDetalle> cut, string texto) =>
        cut.FindAll("button").Any(b => b.TextContent.Trim() == texto);

    private static void AbrirMenuDeCabeceraYPulsar(IRenderedComponent<SubcontrataDetalle> cut, string item)
    {
        // MenuAcciones no pinta sus ítems hasta que se abre.
        cut.Find(".cabecera-identidad .menu-acciones-disparador").Click();
        cut.FindAll(".cabecera-identidad .menu-acciones-item").Single(b => b.TextContent.Trim() == item).Click();
    }

    private static List<string> NombresDeFila(IRenderedComponent<SubcontrataDetalle> cut) =>
        cut.FindAll(".fila-relacion .fila-relacion-nombre").Select(n => n.TextContent.Trim()).ToList();

    // ── Cabecera ──────────────────────────────────────────────────────────

    [Fact]
    public void La_cabecera_identifica_la_subcontrata_con_su_anillo_y_su_nivel_de_servicio()
    {
        Montar();

        var cut = Renderizar();

        var cabecera = cut.Find("[data-pieza=cabecera-identidad]");
        cabecera.QuerySelector("h1")!.TextContent.Should().Be("Transportes Terminator S.L.");
        cabecera.QuerySelector("[data-pieza=anillo]")!.GetAttribute("aria-label").Should().Be("76 % · 29 de 38 al día");
        cabecera.TextContent.Should().Contain("B70005204").And.Contain("Supervisada").And.Contain("5 trabajadores");
    }

    [Fact]
    public void Sin_requisitos_el_anillo_no_inventa_un_porcentaje()
    {
        Montar(ajustar: m => m.Cumplimiento = FraccionCumplimiento.SinRequisitos);

        var cut = Renderizar();

        cut.Find("[data-pieza=anillo]").GetAttribute("aria-label").Should().Be("Sin requisitos documentales todavía");
    }

    [Fact]
    public void Una_subcontrata_que_no_existe_o_esta_fuera_del_alcance_se_ve_igual_y_no_pide_nada_mas()
    {
        ComponentFactories.AddStub<FichaNoEncontrada>();
        var mediador = Montar(ajustar: m => m.Detalle = null);

        var cut = Renderizar();

        cut.RutaListaDeFichaNoEncontrada().Should().Be("/subcontratas");
        cut.Markup.Should().NotContain("Reintentar");
        cut.FindAll("[data-pieza=cabecera-identidad]").Should().BeEmpty();
        mediador.Enviadas.Should().NotContain(p => p is ObtenerTrabajadoresDocumentacionPorSubcontrataQuery
            || p is ObtenerSupervisionSubcontrataQuery || p is ObtenerCredencialAccesoSubcontrataQuery
            || p is ObtenerCumplimientoSubcontrataQuery);
    }

    /// <summary>Revisión puente: un fallo del dato secundario no puede presentarse como «no encontrada».</summary>
    [Fact]
    public void Si_falla_la_consulta_del_anillo_la_ficha_se_abre_sin_porcentaje()
    {
        Montar(ajustar: m => m.FallaElCumplimiento = true);

        var cut = Renderizar();

        cut.Find("[data-pieza=cabecera-identidad] h1").TextContent.Should().Be("Transportes Terminator S.L.");
        cut.Markup.Should().NotContain("No encontramos esta subcontrata");
        cut.Find("[data-pieza=anillo]").GetAttribute("aria-label").Should().Be("Sin requisitos documentales todavía");
    }

    // ── Trabajadores ──────────────────────────────────────────────────────

    [Fact]
    public void Los_trabajadores_salen_del_peor_estado_al_mejor_con_el_vocabulario_de_la_pagina()
    {
        Montar();

        var cut = Renderizar();

        // Vencido antes que Faltante: orden de severidad fijado el 2026-10-03 (SeveridadEstadoDocumento).
        NombresDeFila(cut).Should().Equal("Víctor Vencido", "Fabio Faltante", "Úrsula Urgente", "Pablo Próximo", "Vera Vigente");
        var filas = cut.FindAll(".fila-relacion");
        filas.Select(f => f.QuerySelector(".fila-relacion-estado")!.TextContent.Trim())
            .Should().Equal("Vencido", "Pendiente", "Por vencer", "Por vencer", "Vigente");
        // Rojo lo que ya impide, ámbar lo urgente; «Por vencer» sin urgencia y «Vigente» no tiñen.
        filas.Select(f => f.GetAttribute("data-tono")).Should().Equal("peligro", "peligro", "advertencia", null, null);
        cut.Markup.Should().Contain("Mostrando 5 de 5 · del peor estado al mejor");
    }

    [Fact]
    public void El_filtro_de_estado_es_de_seleccion_multiple_y_Todos_la_borra()
    {
        Montar();
        var cut = Renderizar();

        // Próximo y Urgente comparten rótulo: un solo contador «Por vencer», con los dos.
        cut.FindAll(".filtro-estados-opcion").Select(b => b.TextContent.Trim())
            .Should().Equal("Todos · 5", "Vencido · 1", "Pendiente · 1", "Por vencer · 2", "Vigente · 1");

        cut.FindAll(".filtro-estados-opcion").First(b => b.TextContent.StartsWith("Vencido")).Click();
        cut.FindAll(".filtro-estados-opcion").First(b => b.TextContent.StartsWith("Por vencer")).Click();

        NombresDeFila(cut).Should().Equal("Víctor Vencido", "Úrsula Urgente", "Pablo Próximo");
        cut.Markup.Should().Contain("Mostrando 3 de 5");

        cut.FindAll(".filtro-estados-opcion").First(b => b.TextContent.StartsWith("Todos")).Click();

        NombresDeFila(cut).Should().HaveCount(5);
    }

    [Fact]
    public void Desplegar_un_trabajador_ensena_sus_documentos_con_la_accion_que_pide_cada_estado()
    {
        Montar();
        var cut = Renderizar();

        cut.FindAll(".fila-relacion-desplegar")[0].Click(); // Víctor Vencido
        cut.FindAll(".fila-relacion-desplegar")[1].Click(); // Fabio Faltante

        var subfilas = cut.FindAll(".subcontrata360-subfila");
        subfilas.Should().HaveCount(2);
        subfilas[0].QuerySelector(".subcontrata360-subfila-accion button")!.TextContent.Trim().Should().Be("Gestionar");
        subfilas[1].TextContent.Should().Contain("Pendiente").And.Contain("Se exige y no hay documento");
        subfilas[1].QuerySelector(".subcontrata360-subfila-accion button")!.TextContent.Trim().Should().Be("Gestionar");
    }

    /// <summary>
    /// Regla 8 de LEEME-AUTORIDAD (2026-10-18): quien escribe ve una sola acción, «Gestionar», en cada documento del
    /// trabajador; Consulta y Cliente no ven ninguna acción de escritura.
    /// </summary>
    [Theory]
    [InlineData(Roles.Administrador, true)]
    [InlineData(Roles.DireccionCae, true)]
    [InlineData(Roles.CoordinadorCae, true)]
    [InlineData(Roles.GestorCae, true)]
    [InlineData(Roles.Consulta, false)]
    [InlineData(Roles.Cliente, false)]
    public void El_documento_del_trabajador_ofrece_solo_Gestionar_a_quien_escribe(string rol, bool escribe)
    {
        Montar(rol);
        var cut = Renderizar();

        cut.FindAll(".fila-relacion-desplegar")[0].Click();

        var botones = cut.FindAll(".subcontrata360-subfila-accion button").Select(b => b.TextContent.Trim()).ToList();
        if (escribe)
            botones.Should().NotBeEmpty().And.OnlyContain(b => b == "Gestionar");
        else
            botones.Should().BeEmpty();
    }

    /// <summary>
    /// Tanda 2: la acción de una subfila abre el formulario con la serie de la lista, para «Guardar y siguiente». La
    /// serie son los documentos que piden «Renovar» o «Subir», en el orden en que la lista los pinta (Vencido,
    /// Pendiente, Por vencer urgente); Próximo y Vigente no entran. Abierto por el segundo, sigue por el tercero y
    /// después por el primero.
    /// </summary>
    [Fact]
    public async Task La_accion_de_una_subfila_abre_el_formulario_con_el_resto_de_la_lista_por_delante()
    {
        var mediador = Montar();
        var cut = Renderizar();
        Guid DocumentoDe(string nombre) => mediador.Trabajadores.Single(t => t.TrabajadorNombre == nombre).Documentos.Single().DocumentoId!.Value;

        cut.FindAll(".fila-relacion-desplegar")[1].Click(); // Fabio Faltante
        await cut.Find(".subcontrata360-subfila-accion button").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        cut.Find(".drawer-header").TextContent.Should().Contain("Nuevo documento");
        cut.FindAll(".drawer-pie button").Select(b => b.TextContent.Trim()).Should().Equal("Cancelar", "Guardar", "Guardar y siguiente");

        var drawer = cut.FindComponent<DrawerGestionDocumento>().Instance;
        var pendientes = (IReadOnlyList<PasoSerieDocumento>)typeof(DrawerGestionDocumento)
            .GetField("_pasosPendientes", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(drawer)!;
        pendientes.Should().Equal(
            PasoSerieDocumento.Renovar(DocumentoDe("Úrsula Urgente")),
            PasoSerieDocumento.Renovar(DocumentoDe("Víctor Vencido")));
    }

    [Fact]
    public async Task La_serie_termina_en_el_unico_requisito_pendiente_aunque_se_vean_las_dos_copias_del_renovado()
    {
        var tipo = Guid.NewGuid();
        var anterior = new DocumentoRequeridoDto(Guid.NewGuid(), tipo, "Curso", EstadoDocumento.Vencido, new DateOnly(2026, 1, 1));
        var vigente = new DocumentoRequeridoDto(Guid.NewGuid(), tipo, "Curso", EstadoDocumento.Vigente, new DateOnly(2027, 1, 1));
        var pendiente = new DocumentoRequeridoDto(null, Guid.NewGuid(), "Seguro", EstadoDocumento.Faltante, null);
        Montar(ajustar: m => m.Trabajadores =
        [
            new(Guid.NewGuid(), "Ana Ejemplo", null, EstadoDocumento.Faltante,
                [anterior, pendiente, vigente], new FraccionCumplimiento(1, 2)) { DocumentosParaEstado = [pendiente, vigente] }
        ]);
        var cut = Renderizar();
        cut.Find(".fila-relacion-desplegar").Click();
        var filas = cut.FindAll(".subcontrata360-subfila");
        filas.Should().HaveCount(3);
        var seguro = filas.Single(f => f.TextContent.Contains("Seguro", StringComparison.Ordinal));
        await seguro.QuerySelector(".subcontrata360-subfila-accion button")!.ClickAsync(new MouseEventArgs());

        cut.Find(".drawer-header").TextContent.Should().Contain("Nuevo documento");
        cut.FindAll(".drawer-pie button").Select(b => b.TextContent.Trim()).Should().Equal("Cancelar", "Guardar");
    }

    /// <summary>
    /// La fila resume el documento efectivo y al desplegarla se ven las dos copias.
    /// </summary>
    [Fact]
    public void La_fila_esta_vigente_y_al_desplegarla_se_ven_las_dos_copias_del_mismo_tipo()
    {
        var tipo = Guid.NewGuid();
        var vigente = new DocumentoRequeridoDto(Guid.NewGuid(), tipo, "Aptitud médica", EstadoDocumento.Vigente, new DateOnly(2027, 3, 12));
        Montar(ajustar: m => m.Trabajadores =
        [
            new(Guid.NewGuid(), "Sonia Cano Prieto", "12345678Z", EstadoDocumento.Vigente,
            [
                new DocumentoRequeridoDto(Guid.NewGuid(), tipo, "Aptitud médica", EstadoDocumento.Vencido, new DateOnly(2026, 3, 12)),
                vigente
            ], new FraccionCumplimiento(1, 1)) { DocumentosParaEstado = [vigente] }
        ]);
        var cut = Renderizar();

        cut.Find(".fila-relacion").TextContent.Should().Contain("Vigente").And.NotContain("venció el");
        cut.Find(".fila-relacion").GetAttribute("data-tono").Should().BeNull();
        cut.Find(".fila-relacion-desplegar").Click();

        cut.FindAll(".subcontrata360-subfila").Should().HaveCount(2);
    }

    // ── Sin banda de incidencias ──────────────────────────────────────────

    /// <summary>
    /// Decisión de producto del 2026-10-09: la cabecera no repite en una banda lo que las listas ya dicen. Quién
    /// tiene documentación vencida o pendiente se ve en su fila (y se corrige desde ella); que hay algo por
    /// verificar lo avisa el contador de la pestaña Supervisión.
    /// </summary>
    [Fact]
    public void Con_trabajadores_y_centros_con_problema_no_hay_banda_y_lo_avisan_las_pestanas()
    {
        Montar();

        var cut = Renderizar();

        cut.FindAll("[data-pieza=banda]").Should().BeEmpty();
        cut.FindAll(".pestanas-contador-alerta").Should().HaveCount(2, "Trabajadores y Supervisión siguen en alerta");
    }

    // ── Rol Consulta ──────────────────────────────────────────────────────

    [Fact]
    public void En_Consulta_la_pagina_no_ofrece_ordenes_ni_credenciales_y_no_las_pide()
    {
        var mediador = Montar(Roles.Consulta);

        var cut = Renderizar();

        cut.FindAll(".cabecera-identidad .menu-acciones-disparador").Should().BeEmpty();
        HayBoton(cut, "Registrar verificación").Should().BeFalse();
        cut.Markup.Should().NotContain("Acceso al portal");
        mediador.Enviadas.Should().NotContain(p => p is ObtenerCredencialAccesoSubcontrataQuery);
    }

    // ── Credenciales ──────────────────────────────────────────────────────

    [Fact]
    public void Las_credenciales_no_se_piden_al_abrir_la_pagina_sino_al_pulsar_Ver_credenciales()
    {
        var mediador = Montar();
        var cut = Renderizar();

        // Cada lectura queda auditada en Application: abrir la ficha no debe generar ninguna.
        mediador.Enviadas.Should().NotContain(p => p is ObtenerCredencialAccesoSubcontrataQuery);
        cut.Markup.Should().NotContain("terminator");

        Boton(cut, "Ver credenciales").Click();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("terminator"));
        mediador.Enviadas.OfType<ObtenerCredencialAccesoSubcontrataQuery>().Should().ContainSingle()
            .Which.SubcontrataId.Should().Be(SubcontrataId);
        cut.Markup.Should().NotContain("secreta", "la contraseña llega enmascarada hasta que se revela");
    }

    [Fact]
    public void Sin_doble_factor_la_tarjeta_avisa_y_no_ofrece_pedir_las_credenciales()
    {
        var mediador = Montar(ajustar: m => m.DobleFactor = false);

        var cut = Renderizar();

        cut.Markup.Should().Contain("Activa la autenticación en dos pasos para verlas.");
        HayBoton(cut, "Ver credenciales").Should().BeFalse();
        mediador.Enviadas.Should().NotContain(p => p is ObtenerCredencialAccesoSubcontrataQuery);
    }

    [Fact]
    public void Revelar_vuelve_a_pedir_la_credencial_y_ocultar_la_suelta()
    {
        var mediador = Montar();
        var cut = Renderizar();
        Boton(cut, "Ver credenciales").Click();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("terminator"));

        cut.Find(".subcontrata360-botones button[aria-pressed=false]").Click();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("secreta"));
        mediador.Enviadas.OfType<ObtenerCredencialAccesoSubcontrataQuery>().Should().HaveCount(2,
            "revelar comprueba el doble factor en el momento, no enseña lo que ya tenía");

        cut.Find(".subcontrata360-botones button[aria-pressed=true]").Click();

        cut.Markup.Should().NotContain("secreta");
    }

    /// <summary>La página reutiliza el componente al navegar de una subcontrata a otra: la credencial de la anterior no viaja.</summary>
    [Fact]
    public void Al_pasar_a_otra_subcontrata_no_queda_la_credencial_de_la_anterior()
    {
        var mediador = Montar();
        var cut = Renderizar();
        Boton(cut, "Ver credenciales").Click();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("terminator"));

        var otra = Guid.NewGuid();
        mediador.Detalle = Detalle(id: otra) with { RazonSocial = "Laboratorios Nemesis S.L." };
        cut.Render(p => p.Add(x => x.SubcontrataId, otra));

        cut.WaitForAssertion(() => cut.Find("[data-pieza=cabecera-identidad] h1").TextContent.Should().Be("Laboratorios Nemesis S.L."));
        cut.Markup.Should().NotContain("terminator");
        HayBoton(cut, "Ver credenciales").Should().BeTrue("la credencial de la nueva se pide de nuevo, no se hereda");
    }

    // ── Menú de cabecera ──────────────────────────────────────────────────

    [Fact]
    public void Cambiar_de_nivel_envia_la_orden_con_la_version_que_se_esta_viendo()
    {
        var mediador = Montar();
        var cut = Renderizar();

        AbrirMenuDeCabeceraYPulsar(cut, "Cambiar a Gestionada");

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<CambiarNivelServicioSubcontrataCommand>().Should().ContainSingle()
            .Which.Should().Be(new CambiarNivelServicioSubcontrataCommand(SubcontrataId, NivelServicioSubcontrata.Gestionada, Version)));
    }

    [Fact]
    public void Una_Supervisada_dice_donde_estan_los_documentos_y_lleva_a_sus_trabajadores()
    {
        Montar();
        var cut = Renderizar("?pestana=gestion");

        var vacio = cut.Find(".subcontrata360-seccion .estado-vacio").TextContent;
        vacio.Should().Contain("Los documentos están en cada trabajador")
            .And.NotContain("modelo de datos");

        Boton(cut, "Ver sus trabajadores").Click();

        cut.WaitForAssertion(() => cut.FindAll("[role=tab]")
            .Single(t => t.GetAttribute("aria-selected") == "true")
            .TextContent.Trim().Should().StartWith("Trabajadores"));
        Navegacion.Uri.Should().NotContain("pestana=");
    }
    [Fact]
    public void Eliminar_pregunta_antes_y_al_confirmar_vuelve_al_listado()
    {
        var mediador = Montar();
        var cut = Renderizar();

        AbrirMenuDeCabeceraYPulsar(cut, "Dar de baja la subcontrata");

        mediador.Enviadas.Should().NotContain(p => p is EliminarSubcontrataCommand, "eliminar pregunta antes");
        cut.Find("[role=dialog]").TextContent.Should().Contain("¿Dar de baja la subcontrata ");
        cut.Find("[role=dialog] .modal-pie button[class*=destructivo]").TextContent.Trim().Should().Be("Dar de baja la subcontrata");
        cut.FindAll("button").Last(b => b.ClassList.Any(c => c.Contains("destructivo"))).Click();

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<EliminarSubcontrataCommand>().Should().ContainSingle()
            .Which.Id.Should().Be(SubcontrataId));
        new Uri(Navegacion.Uri).AbsolutePath.Should().Be("/subcontratas");
    }

    [Fact]
    public async Task Eliminar_ofrece_Deshacer_que_restaura_la_subcontrata_y_vuelve_a_su_ficha()
    {
        var mediador = Montar();
        var cut = Renderizar();

        AbrirMenuDeCabeceraYPulsar(cut, "Dar de baja la subcontrata");
        cut.FindAll("button").Last(b => b.ClassList.Any(c => c.Contains("destructivo"))).Click();
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<EliminarSubcontrataCommand>().Should().ContainSingle());

        var avisos = Services.GetRequiredService<ToastService>();
        var aviso = avisos.Mensajes.Should().ContainSingle(m => m.TextoAccion == "Deshacer").Subject;
        await cut.InvokeAsync(() => avisos.EjecutarAccionAsync(aviso.Id));

        mediador.Enviadas.OfType<RestaurarSubcontrataCommand>().Should().ContainSingle().Which.Id.Should().Be(SubcontrataId);
        new Uri(Navegacion.Uri).AbsolutePath.Should().Be($"/subcontratas/{SubcontrataId}");
    }

    [Fact]
    public async Task Vehiculos_va_entre_Centros_y_Agenda_y_se_carga_solo_al_abrir_su_pestana()
    {
        var mediador = Montar();
        var cut = Renderizar();
        mediador.Enviadas.Should().NotContain(q => q is ObtenerVehiculosQuery);
        var pestanas = cut.FindAll("[role=tab]").Select(t => t.TextContent.Trim()).ToList();
        pestanas.FindIndex(t => t.StartsWith("Vehículos")).Should().Be(pestanas.FindIndex(t => t.StartsWith("Centros")) + 1);
        pestanas.FindIndex(t => t.StartsWith("Agenda")).Should().Be(pestanas.FindIndex(t => t.StartsWith("Vehículos")) + 1);

        await cut.FindAll("[role=tab]").Single(t => t.TextContent.StartsWith("Vehículos"))
            .ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        mediador.Enviadas.OfType<ObtenerVehiculosQuery>().Should().ContainSingle().Which.SubcontrataId.Should().Be(SubcontrataId);
        Navegacion.Uri.Should().Contain("pestana=vehiculos");
        cut.Markup.Should().Contain("Sin vehículos registrados");
    }

    [Theory]
    [InlineData(1, "1 trabajador")]
    [InlineData(3, "3 trabajadores")]
    public void Centros_muestra_el_titular_y_los_trabajadores_asignados_sin_inventar_un_porcentaje(int trabajadores, string cifra)
    {
        var mediador = Montar();
        mediador.Centros = [new CentroConActividadDto(CentroId, "Almacén Vigo", "Cyberdyne Ibérica S.A.", trabajadores)];
        var cut = Renderizar("?pestana=centros");
        cut.Find(".fila-relacion-detalle").TextContent.Should().Be($"Cyberdyne Ibérica S.A. · {cifra}").And.NotContain("%");
        cut.Find(".fila-relacion").TextContent.Should().NotContain("%");
    }

    private static DocumentoListaDto DocumentoDeEmpresa(string nombre, EstadoDocumento estado) =>
        new(Guid.NewGuid(), AmbitoAplicacion.Empresa, "Transportes Terminator S.L.", nombre,
            DiaDeNegocio.Hoy().AddDays(-180), DiaDeNegocio.Hoy().AddDays(estado == EstadoDocumento.Vencido ? -1 : 90), estado, null, [], Guid.NewGuid());

    [Theory]
    [InlineData(NivelServicioSubcontrata.Gestionada, "gestion", Roles.GestorCae)]
    [InlineData(NivelServicioSubcontrata.Gestionada, "supervision", Roles.GestorCae)]
    [InlineData(NivelServicioSubcontrata.Supervisada, "gestion", Roles.GestorCae)]
    [InlineData(NivelServicioSubcontrata.Supervisada, "supervision", Roles.GestorCae)]
    [InlineData(NivelServicioSubcontrata.Gestionada, "gestion", Roles.Cliente)]
    [InlineData(NivelServicioSubcontrata.Supervisada, "supervision", Roles.Cliente)]
    public void Nivel_de_servicio_determina_rotulo_contenido_contador_y_ambos_enlaces_sin_guarda_de_rol(
        NivelServicioSubcontrata nivel, string pesta, string rol)
    {
        var m = Montar(rol, x =>
        {
            x.Detalle = Detalle(nivel);
            x.DocumentosGestion.Add(DocumentoDeEmpresa("RNT gestionado", EstadoDocumento.Vencido));
            x.DocumentosGestion.Add(DocumentoDeEmpresa("Seguro gestionado", EstadoDocumento.Vigente));
        });
        var cut = Renderizar($"?pestana={pesta}");
        var gestionada = nivel == NivelServicioSubcontrata.Gestionada;
        // Supervisada: «supervision» enlaza Plataformas (índice 2); «gestion» sigue en Documentación (índice 1), sin contenido.
        var documentacion = !gestionada && pesta == "gestion";
        var tab = cut.FindAll("[role=tab]")[gestionada || documentacion ? 1 : 2];
        if (documentacion)
        {
            tab.TextContent.Should().StartWith("Documentación");
        }
        else
        {
            tab.TextContent.Should().StartWith(gestionada ? "Gestión" : "Plataformas");
            tab.TextContent.Should().Contain(gestionada ? "documentos con problema en la gestión" : "incidencias en la supervisión");
            tab.TextContent.Should().Contain("1");
        }
        cut.FindAll("[role=tab]").Should().HaveCount(gestionada ? 7 : 8);
        tab.GetAttribute("aria-selected").Should().Be("true");
        cut.Find(".pestanas-boton-activa").TextContent.Should().Be(tab.TextContent);
        if (gestionada)
        {
            var seccion = cut.Find("[data-gestion-documental]");
            cut.FindAll(".cabecera-identidad-acciones button").Select(b => b.TextContent).Should().NotContain(t => t.Contains("Registrar verificación"));
            seccion.TextContent.Should().Contain("Gestionada: tu equipo guarda y renueva").And.Contain("RNT gestionado").And.Contain("Seguro gestionado");
            seccion.QuerySelectorAll(".fila-relacion .badge").Select(b => b.TextContent.Trim()).Should().Equal("Vencido", "Vigente");
            // El icono de cada documento tiene que existir en el catálogo de Icono: un nombre inexistente pinta un cuadro vacío a la izquierda de la fila.
            var iconos = seccion.QuerySelectorAll(".fila-relacion .fila-relacion-icono svg").ToList();
            iconos.Should().HaveCount(2);
            iconos.Should().OnlyContain(i => i.QuerySelectorAll("*").Length > 0, "el icono de la fila de Gestión no puede salir vacío");
            seccion.QuerySelectorAll(".fila-relacion").First().GetAttribute("data-tono").Should().Be("peligro");
            var q = m.Enviadas.OfType<ObtenerDocumentosQuery>().Should().ContainSingle().Which;
            q.PropietarioId.Should().Be(SubcontrataId);
            q.Ambito.Should().Be(AmbitoAplicacion.Empresa);
            q.TrabajadorId.Should().BeNull();
            q.OrdenarPor.Should().Be(ObtenerDocumentosQuery.OrdenPorSeveridad);
            m.Enviadas.OfType<ObtenerSupervisionSubcontrataQuery>().Should().BeEmpty();
        }
        else
        {
            if (!documentacion) cut.Markup.Should().Contain("Cumplimiento de la subcontrata en las plataformas del titular de cada centro");
            cut.Markup.Should().NotContain("RNT gestionado");
            m.Enviadas.OfType<ObtenerDocumentosQuery>().Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Plataformas_muestra_solo_incidencias_por_defecto_y_el_filtro_Todo_enseña_el_resto()
    {
        Montar();
        var cut = Renderizar("?pestana=supervision");
        var chips = cut.FindAll("section[aria-label=Plataformas] button.subcontrata360-filtro");
        chips.Select(c => c.TextContent.Trim()).Should().Equal("Solo incidencias · 1", "Todo · 2");
        chips[0].GetAttribute("aria-pressed").Should().Be("true");
        cut.Markup.Should().Contain("Formación Art. 19").And.NotContain("Aptitud médica");

        await chips[1].ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        cut.Markup.Should().Contain("Formación Art. 19").And.Contain("Aptitud médica");
        cut.FindAll("button.subcontrata360-filtro")[1].GetAttribute("aria-pressed").Should().Be("true");
    }

    [Fact]
    public void Plataformas_cabecera_de_grupo_pone_Cliente_antes_del_Centro_y_enlaza_a_su_Centro_360()
    {
        Montar();
        var cut = Renderizar("?pestana=supervision");

        var grupo = cut.Find("li.subcontrata360-grupo");
        // Orden de la maqueta: «Cliente ›» y debajo el Centro.
        grupo.Children[0].TextContent.Trim().Should().Be("Cyberdyne Ibérica S.A. ›Almacén Vigo");
        grupo.QuerySelector(".subcontrata360-grupo-cliente")!.TextContent.Trim().Should().Be("Cyberdyne Ibérica S.A. ›");
        grupo.QuerySelector("strong")!.TextContent.Trim().Should().Be("Almacén Vigo");

        var enlace = grupo.QuerySelector("a")!;
        enlace.GetAttribute("href").Should().Be($"/centros/{CentroId}");
        enlace.TextContent.Trim().Should().Be("Ir al Centro 360");
        // El nombre accesible empieza por el texto visible y dice de qué Centro habla.
        enlace.GetAttribute("aria-label").Should().Be("Ir al Centro 360 de Almacén Vigo");
    }

    [Fact]
    public void Plataformas_sin_incidencias_muestra_el_estado_vacio_con_el_filtro_en_cero()
    {
        Montar(ajustar: m => m.Supervision = new SupervisionSubcontrataDto(
            [
                new SupervisionCentroDto(CentroId, "Almacén Vigo", "Cyberdyne Ibérica S.A.",
                [
                    new SupervisionTipoDto(Guid.NewGuid(), "Aptitud médica", Exigido: true, EstadoSupervision.Vigente,
                        new UltimaVerificacionDto(Guid.NewGuid(), new DateOnly(2026, 9, 20), ResultadoVerificacionExterna.Valido, new DateOnly(2027, 9, 20), null, true, "captura.png", Guid.NewGuid())),
                ])
            ],
            [new CentroSeleccionableDto(CentroId, "Almacén Vigo", "Cyberdyne Ibérica S.A.")]));
        var cut = Renderizar("?pestana=supervision");

        cut.FindAll("section[aria-label=Plataformas] button.subcontrata360-filtro").Select(c => c.TextContent.Trim())
            .Should().Equal("Solo incidencias · 0", "Todo · 1");
        cut.Markup.Should().Contain("Sin incidencias en plataformas").And.NotContain("Aptitud médica");
    }

    [Fact]
    public void En_Supervisada_Documentacion_va_antes_que_Plataformas_y_solo_esta_lleva_el_recuento_de_incidencias()
    {
        Montar();
        var cut = Renderizar();
        var tabs = cut.FindAll("[role=tab]").Select(t => t.TextContent.Trim()).ToList();
        tabs[1].Should().StartWith("Documentación").And.NotContain("1");
        tabs[2].Should().StartWith("Plataformas1");
    }

    [Fact]
    public async Task Cambio_de_nivel_desde_el_panel_actualiza_la_misma_pestana_sin_navegar_ni_recrear_la_ficha()
    {
        var m = Montar();
        m.DocumentosGestion.Add(DocumentoDeEmpresa("RNT gestionado", EstadoDocumento.Vencido));
        var cut = Renderizar("?pestana=supervision&extra=conservar");
        var uri = Navegacion.Uri;
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();
        await cut.InvokeAsync(() => workspace.AbrirAsync(EntidadWorkspace.Subcontrata, SubcontrataId, "Transportes", "informacion"));
        m.Detalle = m.Detalle! with { NivelServicio = NivelServicioSubcontrata.Gestionada };
        await cut.InvokeAsync(workspace.CerrarAsync);
        cut.WaitForAssertion(() => cut.Find(".pestanas-boton-activa").TextContent.Should().StartWith("Gestión"));
        cut.Find("[data-gestion-documental]").TextContent.Should().Contain("RNT gestionado");
        Navegacion.Uri.Should().Be(uri);
        await cut.InvokeAsync(() => workspace.AbrirAsync(EntidadWorkspace.Subcontrata, SubcontrataId, "Transportes", "informacion"));
        m.Detalle = m.Detalle with { NivelServicio = NivelServicioSubcontrata.Supervisada };
        await cut.InvokeAsync(workspace.CerrarAsync);
        cut.WaitForAssertion(() => cut.Find(".pestanas-boton-activa").TextContent.Should().StartWith("Plataformas"));
        cut.FindAll("[data-gestion-documental]").Should().BeEmpty();
    }

    /// <summary>
    /// En el panel se cambian los Clientes empresariales de la Subcontrata: al cerrarlo, la ficha enseña sus nombres y vuelve a
    /// pedir los Centros en los que se puede verificar.
    /// </summary>
    [Fact]
    public async Task Al_cerrar_el_panel_la_ficha_ensena_las_relaciones_nuevas_y_relee_la_supervision()
    {
        ClienteSelectorDto anterior = new(Guid.NewGuid(), "Refrielectric S.A."), nuevo = new(Guid.NewGuid(), "Talleres Arrasate S.Coop.");
        var m = Montar(ajustar: x =>
        {
            x.ClientesDelSelector.AddRange([anterior, nuevo]);
            x.Detalle = Detalle() with { ClienteIds = [anterior.Id] };
        });
        var cut = Renderizar("?pestana=ficha");
        cut.Markup.Should().Contain(anterior.RazonSocial);
        var lecturas = m.Enviadas.OfType<ObtenerSupervisionSubcontrataQuery>().Count();
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();
        await cut.InvokeAsync(() => workspace.AbrirAsync(EntidadWorkspace.Subcontrata, SubcontrataId, "Transportes", "informacion"));

        m.Detalle = m.Detalle! with { ClienteIds = [nuevo.Id] };
        await cut.InvokeAsync(workspace.CerrarAsync);

        cut.WaitForAssertion(() => cut.Markup.Should().Contain(nuevo.RazonSocial).And.NotContain(anterior.RazonSocial));
        cut.WaitForAssertion(() => m.Enviadas.OfType<ObtenerSupervisionSubcontrataQuery>().Should().HaveCount(lecturas + 1));
    }

    [Fact]
    public void Gestion_es_diferida_completa_y_no_se_repite_al_reabrir_la_pestana()
    {
        var m = Montar(ajustar: x => x.Detalle = Detalle(NivelServicioSubcontrata.Gestionada));
        m.DocumentosGestion.AddRange(Enumerable.Range(0, 101).Select(i => DocumentoDeEmpresa($"Registro {i}", EstadoDocumento.Vigente)));
        var cut = Renderizar();
        m.Enviadas.OfType<ObtenerDocumentosQuery>().Should().BeEmpty();
        cut.FindAll("[role=tab]")[1].Click();
        cut.WaitForAssertion(() => cut.FindAll("[data-gestion-documental] .fila-relacion").Count.Should().Be(101));
        m.Enviadas.OfType<ObtenerDocumentosQuery>().Select(q => q.Pagina).Should().Equal(1, 2);
        new Uri(Navegacion.Uri).Query.Should().Be("?pestana=gestion");
        cut.FindAll("[role=tab]")[0].Click();
        cut.FindAll("[role=tab]")[1].Click();
        m.Enviadas.OfType<ObtenerDocumentosQuery>().Should().HaveCount(2);
    }

    [Fact]
    public void Error_de_Gestion_no_se_disfraza_de_vacio_y_el_reintento_lee_de_nuevo()
    {
        var m = Montar(ajustar: x => { x.Detalle = Detalle(NivelServicioSubcontrata.Gestionada); x.FallaGestion = true; });
        var cut = Renderizar("?pestana=gestion");
        cut.Find("[data-gestion-documental] .estado-vacio").TextContent.Should().Contain("No pudimos cargar");
        m.FallaGestion = false;
        cut.Find("[data-gestion-documental] .estado-vacio button").Click();
        cut.WaitForAssertion(() => cut.Find("[data-gestion-documental]").TextContent.Should().Contain("Sin documentos de empresa registrados visibles."));
        m.Enviadas.OfType<ObtenerDocumentosQuery>().Should().HaveCount(2);
    }

    [Fact]
    public async Task Respuesta_tardia_de_Gestion_no_sustituye_los_documentos_de_otra_Empresa_contraparte()
    {
        var m = Montar(ajustar: x => x.Detalle = Detalle(NivelServicioSubcontrata.Gestionada));
        var siguiente = Guid.NewGuid();
        m.DetallesPorId[siguiente] = m.Detalle! with { Id = siguiente, RazonSocial = "Empresa B" };
        m.DocumentosGestion.Add(DocumentoDeEmpresa("Documento de B", EstadoDocumento.Vigente));
        var pendiente = new TaskCompletionSource<ResultadoPaginado<DocumentoListaDto>>();
        m.GestionPendiente[SubcontrataId] = pendiente.Task;
        Navegacion.NavigateTo($"subcontratas/{SubcontrataId}?pestana=gestion");
        var cut = Render<SubcontrataDetalle>(p => p.Add(x => x.SubcontrataId, SubcontrataId));
        cut.WaitForAssertion(() => m.Enviadas.OfType<ObtenerDocumentosQuery>().Should().ContainSingle());
        Navegacion.NavigateTo($"subcontratas/{siguiente}?pestana=gestion");
        cut.Render(p => p.Add(x => x.SubcontrataId, siguiente));
        pendiente.SetResult(new([DocumentoDeEmpresa("Documento anterior", EstadoDocumento.Vencido)], 1, 1, 100));
        await cut.InvokeAsync(() => Task.CompletedTask);
        cut.WaitForAssertion(() => cut.Find("[data-gestion-documental]").TextContent.Should().Contain("Documento de B").And.NotContain("Documento anterior"));
    }

    [Fact]
    public void El_nombre_del_documento_de_Gestion_abre_su_panel_existente()
    {
        var m = Montar(ajustar: x => x.Detalle = Detalle(NivelServicioSubcontrata.Gestionada));
        var documento = DocumentoDeEmpresa("RNT gestionado", EstadoDocumento.Vencido);
        m.DocumentosGestion.Add(documento);
        var cut = Renderizar("?pestana=gestion");
        cut.Find("[data-gestion-documental] button.fila-relacion-nombre").Click();
        Services.GetRequiredService<ContextWorkspaceService>().FrameActual.Should().Be(new WorkspaceFrame(EntidadWorkspace.Documento, documento.Id, documento.TipoDocumentoNombre, "informacion"));
    }

    // ── Supervisión ───────────────────────────────────────────────────────

    [Fact]
    public void La_supervision_ensena_solo_lo_exigido_y_ofrece_verificar_lo_que_no_esta_comprobado()
    {
        Montar();

        var cut = Renderizar("?pestana=supervision");
        MostrarTodoPlataformas(cut);

        NombresDeFila(cut).Should().Equal("Formación Art. 19", "Aptitud médica");
        var filas = cut.FindAll(".fila-relacion");
        filas[0].TextContent.Should().Contain("Sin verificar").And.Contain("Nunca comprobada");
        filas[0].GetAttribute("data-tono").Should().Be("peligro");
        filas[0].QuerySelectorAll("button").Select(b => b.TextContent.Trim()).Should().Contain("Gestionar");
        filas[1].QuerySelectorAll("button").Select(b => b.TextContent.Trim()).Should().NotContain("Gestionar");
        cut.FindAll(".fila-relacion button").Select(b => b.TextContent.Trim()).Should().NotContain("Verificar", "regla 8: una sola acción, «Gestionar»");
        filas[1].QuerySelector("a.subcontrata360-enlace")!.GetAttribute("href").Should().StartWith("/subcontratas/verificaciones/");
    }

    /// <summary>
    /// Regla 8 de LEEME-AUTORIDAD (Chris, 2026-10-18): «Gestionar» en una fila de supervisión no registra nada con un clic: abre
    /// el formulario «Registrar verificación» con el Centro y el tipo de la fila ya elegidos, y la verificación solo
    /// se registra al confirmar con «Guardar verificación»; cancelar no deja rastro.
    /// </summary>
    [Fact]
    public async Task Gestionar_en_una_fila_de_supervision_abre_el_formulario_y_solo_registra_al_confirmar()
    {
        var tipo = new TipoDocumentoListaDto(Guid.NewGuid(), "Formación Art. 19", null, false, 1, AmbitoAplicacion.Trabajador, default, default,
            null, null, null, null, false, false, false, default, []);
        var mediador = Montar(ajustar: m =>
        {
            m.TiposCatalogo.Add(tipo);
            m.Supervision = new SupervisionSubcontrataDto(
                [new SupervisionCentroDto(CentroId, "Almacén Vigo", "Cyberdyne Ibérica S.A.",
                    [new SupervisionTipoDto(tipo.Id, tipo.Nombre, Exigido: true, EstadoSupervision.SinVerificar, null)])],
                [new CentroSeleccionableDto(CentroId, "Almacén Vigo", "Cyberdyne Ibérica S.A.")]);
        });
        var cut = Renderizar("?pestana=supervision");

        await cut.FindAll(".fila-relacion button").Single(b => b.TextContent.Trim() == "Gestionar").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.FindAll(".drawer-panel").Should().ContainSingle());
        mediador.Enviadas.Should().NotContain(p => p is RegistrarVerificacionExternaSubcontrataCommand, "un clic solo abre el formulario");

        // Sin evidencia no se guarda (Flujos 09): el error sale en el campo y no se envía nada.
        await cut.Find(".drawer-pie").QuerySelectorAll("button").Single(b => b.TextContent.Trim() == "Guardar verificación").ClickAsync(new MouseEventArgs());
        cut.Find(".drawer-panel").TextContent.Should().Contain("Adjunta la captura o el PDF del registro.");
        mediador.Enviadas.Should().NotContain(p => p is RegistrarVerificacionExternaSubcontrataCommand, "la evidencia es obligatoria");

        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromBinary([1, 2, 3], "rea.pdf", contentType: "application/pdf"));
        cut.WaitForAssertion(() => cut.Find(".drawer-panel").TextContent.Should().NotContain("Adjunta la captura o el PDF del registro."));
        await cut.Find(".drawer-pie").QuerySelectorAll("button").Single(b => b.TextContent.Trim() == "Guardar verificación").ClickAsync(new MouseEventArgs());

        var comando = mediador.Enviadas.OfType<RegistrarVerificacionExternaSubcontrataCommand>().Should().ContainSingle().Subject;
        comando.EvidenciaNombreArchivo.Should().Be("rea.pdf");
        comando.SubcontrataId.Should().Be(SubcontrataId);
        comando.CentroId.Should().Be(CentroId, "el Centro de la fila llega elegido");
        comando.TipoDocumentoId.Should().Be(tipo.Id, "el tipo de la fila llega elegido");
        Services.GetRequiredService<ToastService>().Mensajes.Should()
            .Contain(t => t.Mensaje == "Verificación de «Formación Art. 19» guardada.", "el aviso nombra el tipo verificado (Flujos 09)");
    }

    [Fact]
    public async Task Al_actualizar_los_Centros_la_ficha_conserva_el_tipo_y_la_evidencia_para_el_reintento()
    {
        var disponible = Guid.NewGuid();
        var tipo = new TipoDocumentoListaDto(Guid.NewGuid(), "Curso", null, false, 1, AmbitoAplicacion.Trabajador, default, default,
            null, null, null, null, false, false, false, default, []);
        var mediador = Montar(ajustar: m =>
        {
            m.TiposCatalogo.Add(tipo);
            m.Supervision = new SupervisionSubcontrataDto(
                [new SupervisionCentroDto(CentroId, "Centro A", "Empresa A",
                    [new SupervisionTipoDto(tipo.Id, tipo.Nombre, true, EstadoSupervision.SinVerificar, null)])],
                [new CentroSeleccionableDto(CentroId, "Centro A", "Empresa A")]);
            m.ResultadoRegistrarVerificacion = Result.Fallo(Error.Crear("VerificacionExterna.CentroNoEncontrado", "No encontramos este centro."));
        });
        var cut = Renderizar("?pestana=supervision");
        await cut.FindAll(".fila-relacion button").Single(b => b.TextContent.Trim() == "Gestionar").ClickAsync(new MouseEventArgs());
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromBinary([1, 2, 3], "curso.pdf", contentType: "application/pdf"));
        cut.WaitForAssertion(() => cut.Find(".drawer-panel").TextContent.Should().Contain("curso.pdf"));
        mediador.Supervision = new SupervisionSubcontrataDto(
            [new SupervisionCentroDto(CentroId, "Centro A", "Empresa A", [], FaltaVinculoConElCliente: true)],
            [new CentroSeleccionableDto(disponible, "Centro B", "Empresa B")]);

        await cut.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Guardar verificación").ClickAsync(new MouseEventArgs());

        cut.Find(".drawer-panel").TextContent.Should().Contain("Falta vincular la Subcontrata con el Cliente Empresa A");
        var presupuesto = (PresupuestoMemoriaDocumentos)Services.GetRequiredService<IPresupuestoMemoriaDocumentos>();
        presupuesto.Reservado.Should().Be(3, "la evidencia se conserva para el segundo envío");
        var centro = cut.FindComponents<CampoSelect>().Single(c => c.Instance.Etiqueta == "Centro");
        centro.Instance.Valor.Should().BeEmpty();
        centro.FindAll("option").Select(o => o.GetAttribute("value")).Should().Equal(string.Empty, disponible.ToString());
        mediador.ResultadoRegistrarVerificacion = Result.Exito();
        await centro.Find("select").ChangeAsync(new ChangeEventArgs { Value = disponible.ToString() });
        await cut.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Guardar verificación").ClickAsync(new MouseEventArgs());

        presupuesto.Reservado.Should().Be(0, "la verificación ya está guardada");
        var envios = mediador.Enviadas.OfType<RegistrarVerificacionExternaSubcontrataCommand>().ToList();
        envios.Select(c => c.CentroId).Should().Equal(CentroId, disponible);
        envios[1].Should().BeEquivalentTo(envios[0] with { CentroId = disponible });
    }

    [Fact]
    public void Un_Centro_donde_no_se_puede_verificar_y_sin_vinculo_que_falte_queda_sin_boton_y_sin_aviso()
    {
        Montar(ajustar: m => m.Supervision = new SupervisionSubcontrataDto(
            [new SupervisionCentroDto(CentroId, "Oficina propia", "Empresa propia S.L.",
                [new SupervisionTipoDto(Guid.NewGuid(), "Formación Art. 19", Exigido: true, EstadoSupervision.SinVerificar, null)])],
            [new CentroSeleccionableDto(Guid.NewGuid(), "Nave Lugo", "Tyrell Iberia S.L.")]));

        var cut = Renderizar("?pestana=supervision");

        cut.Find(".fila-relacion").TextContent.Should().Contain("Formación Art. 19").And.NotContain("Falta vincular");
        cut.FindAll(".fila-relacion button").Should().NotContain(b => b.TextContent.Trim() == "Gestionar");
    }

    [Fact]
    public void Sin_vinculo_con_el_Cliente_la_fila_no_ofrece_gestionar_y_lo_explica()
    {
        var otroCentroId = Guid.NewGuid();
        Montar(ajustar: m => m.Supervision = new SupervisionSubcontrataDto(
            [new SupervisionCentroDto(CentroId, "Almacén Vigo", "Cyberdyne Ibérica S.A.",
                [new SupervisionTipoDto(Guid.NewGuid(), "Formación Art. 19", Exigido: true, EstadoSupervision.SinVerificar, null)],
                FaltaVinculoConElCliente: true)],
            [new CentroSeleccionableDto(otroCentroId, "Nave Lugo", "Tyrell Iberia S.L.")]));

        var cut = Renderizar("?pestana=supervision");

        cut.FindAll(".fila-relacion button").Should().NotContain(b => b.TextContent.Trim() == "Gestionar");
        cut.Find(".subcontrata360-grupo").TextContent.Should()
            .Contain("Falta vincular la Subcontrata con el Cliente Cyberdyne Ibérica S.A.");
    }

    [Fact]
    public void La_supervision_muestra_el_vinculo_pendiente_aunque_el_Centro_ya_no_exija_documentos()
    {
        Montar(ajustar: m => m.Supervision = new SupervisionSubcontrataDto(
            [new SupervisionCentroDto(CentroId, "Centro A", "Empresa A", [], FaltaVinculoConElCliente: true)], []));

        var cut = Renderizar("?pestana=supervision");

        cut.Find(".subcontrata360-grupo").TextContent.Should().Contain("Falta vincular la Subcontrata con el Cliente Empresa A");
        cut.FindAll("button.subcontrata360-filtro").Select(c => c.TextContent.Trim())
            .Should().Equal("Solo incidencias · 1", "Todo · 1");
        cut.FindAll(".fila-relacion").Should().BeEmpty();
        MostrarTodoPlataformas(cut);
        cut.Find(".subcontrata360-grupo").TextContent.Should().Contain("Centro A");
    }

    [Fact]
    public async Task El_alta_general_muestra_el_vinculo_pendiente_y_deja_elegir_el_Centro()
    {
        var disponible = Guid.NewGuid();
        Montar(ajustar: m => m.Supervision = new SupervisionSubcontrataDto(
            [new SupervisionCentroDto(CentroId, "Centro A", "Empresa A",
                [new SupervisionTipoDto(Guid.NewGuid(), "Curso", true, EstadoSupervision.SinVerificar, null)],
                FaltaVinculoConElCliente: true)],
            [new CentroSeleccionableDto(disponible, "Centro B", "Empresa B")]));
        var cut = Renderizar("?pestana=supervision");

        await cut.FindAll(".cabecera-identidad-acciones button").Single(b => b.TextContent.Trim() == "Registrar verificación")
            .ClickAsync(new MouseEventArgs());

        var panel = cut.Find(".drawer-panel");
        panel.TextContent.Should().Contain("Centro A").And.Contain("Falta vincular la Subcontrata con el Cliente Empresa A");
        var centro = cut.FindComponents<CampoSelect>().Single(c => c.Instance.Etiqueta == "Centro");
        centro.Instance.Valor.Should().BeEmpty();
        centro.FindAll("option").Select(o => o.GetAttribute("value")).Should().Equal(string.Empty, disponible.ToString());
        await centro.Find("select").ChangeAsync(new ChangeEventArgs { Value = disponible.ToString() });
        cut.Find(".drawer-panel").TextContent.Should().NotContain("Falta vincular");
    }

    [Theory]
    [InlineData(EstadoSupervision.Vigente)]
    [InlineData(EstadoSupervision.Proximo)]
    public void Sin_vinculo_con_el_Cliente_el_Centro_es_una_incidencia_aunque_sus_verificaciones_no_pidan_nada(EstadoSupervision estado)
    {
        Montar(ajustar: m => m.Supervision = new SupervisionSubcontrataDto(
            [new SupervisionCentroDto(CentroId, "Almacén Vigo", "Cyberdyne Ibérica S.A.",
                [
                    new SupervisionTipoDto(Guid.NewGuid(), "Formación Art. 19", Exigido: true, estado, null),
                    new SupervisionTipoDto(Guid.NewGuid(), "Reconocimiento médico", Exigido: true, estado, null)
                ],
                FaltaVinculoConElCliente: true)],
            []));

        var cut = Renderizar("?pestana=supervision");

        const string aviso = "Falta vincular la Subcontrata con el Cliente Cyberdyne Ibérica S.A.";
        var chips = cut.FindAll("button.subcontrata360-filtro");
        chips[0].TextContent.Should().Contain("1", "el vínculo ausente cuenta una vez por Centro");
        chips[0].GetAttribute("aria-pressed").Should().Be("true");
        cut.FindAll("[role=tab]").Single(t => t.TextContent.Contains("Plataformas")).TextContent.Should()
            .Contain("1").And.Contain("incidencias en la supervisión");
        cut.Markup.Split(aviso).Length.Should().Be(2, "se dice una vez, no en cada fila");
        cut.FindAll(".fila-relacion").Should().BeEmpty("en «Solo incidencias» no hay tipos que verificar");

        MostrarTodoPlataformas(cut);

        cut.FindAll(".fila-relacion").Should().HaveCount(2);
        cut.Markup.Split(aviso).Length.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_formulario_de_verificacion_no_preselecciona_otro_Centro_que_el_pedido(bool pedidoSeleccionable)
    {
        var otroCentroId = Guid.NewGuid();
        Montar();
        var cut = Render<DrawerVerificacionExternaSubcontrata>(p => p
            .Add(x => x.SubcontrataId, SubcontrataId)
            .Add(x => x.CentrosSeleccionables, [new CentroSeleccionableDto(otroCentroId, "Nave Lugo", "Tyrell Iberia S.L.")]));

        await cut.InvokeAsync(() => cut.Instance.AbrirAsync(pedidoSeleccionable ? otroCentroId : Guid.NewGuid()));

        var centro = cut.FindComponents<CampoSelect>().Single(c => c.Instance.Etiqueta == "Centro");
        centro.Instance.Valor.Should().Be(pedidoSeleccionable ? otroCentroId.ToString() : string.Empty);
    }

    [Fact]
    public void La_pestana_de_la_URL_que_no_existe_cae_en_Trabajadores()
    {
        Montar();

        var cut = Renderizar("?pestana=inventada");

        NombresDeFila(cut).Should().HaveCount(5);
    }

    [Fact]
    public void Eliminar_una_verificacion_pregunta_antes_y_envia_la_orden_de_esa_verificacion()
    {
        var mediador = Montar();
        var verificacion = mediador.Supervision.Centros[0].Tipos[1].UltimaVerificacion!.Id;
        var cut = Renderizar("?pestana=supervision");
        MostrarTodoPlataformas(cut);

        cut.Find(".fila-relacion .menu-acciones-disparador").Click();
        cut.FindAll(".fila-relacion .menu-acciones-item").Single(i => i.TextContent.Trim() == "Eliminar").Click();

        mediador.Enviadas.Should().NotContain(p => p is EliminarVerificacionExternaSubcontrataCommand, "eliminar pregunta antes");
        cut.FindAll("button").Last(b => b.ClassList.Any(c => c.Contains("destructivo"))).Click();

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<EliminarVerificacionExternaSubcontrataCommand>().Should().ContainSingle()
            .Which.Id.Should().Be(verificacion));
    }

    // ── Flujos 09 (paquete del 20-10): verificación externa ──────────────

    private static SupervisionSubcontrataDto SupervisionSinVerificaciones() =>
        new([], [new CentroSeleccionableDto(CentroId, "Almacén Vigo", "Cyberdyne Ibérica S.A.")]);

    [Fact]
    public void Sin_verificaciones_la_lista_dice_quien_las_hace_segun_el_nivel_y_ofrece_anadir()
    {
        Montar(ajustar: m => m.Supervision = SupervisionSinVerificaciones());

        var cut = Renderizar("?pestana=supervision");

        var vacio = cut.Find("section[aria-label=Plataformas]").TextContent;
        vacio.Should().Contain("Sin verificaciones externas")
            .And.Contain("Con nivel Gestionada, TALVEG las hace por la Empresa; con Supervisada, las registra el Gestor CAE.");
        cut.FindAll("section[aria-label=Plataformas] button").Select(b => b.TextContent.Trim()).Should().Contain("Registrar verificación");
    }

    [Fact]
    public void En_Consulta_la_lista_sin_verificaciones_no_ofrece_anadir()
    {
        Montar(Roles.Consulta, m => m.Supervision = SupervisionSinVerificaciones());

        var cut = Renderizar("?pestana=supervision");

        cut.Find("section[aria-label=Plataformas]").TextContent.Should().Contain("Sin verificaciones externas");
        cut.FindAll("section[aria-label=Plataformas] button").Select(b => b.TextContent.Trim()).Should().NotContain("Registrar verificación");
    }

    [Fact]
    public void Si_falla_la_lectura_de_verificaciones_el_error_no_se_disfraza_de_vacio_y_ofrece_reintentar()
    {
        Montar(ajustar: m => m.FallaLaSupervision = true);

        var cut = Renderizar("?pestana=supervision");

        var seccion = cut.Find("section[aria-label=Plataformas]").TextContent;
        seccion.Should().Contain("No se han podido cargar las verificaciones.").And.Contain("Reintentar");
        seccion.Should().NotContain("Sin verificaciones externas");
    }

    [Fact]
    public async Task El_formulario_de_verificacion_se_titula_Anadir_con_la_Subcontrata_y_su_identificacion_y_guarda_con_Guardar()
    {
        Montar();
        var cut = Renderizar("?pestana=supervision");

        await cut.FindAll(".cabecera-identidad-acciones button").Single(b => b.TextContent.Trim() == "Registrar verificación").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.FindAll(".drawer-panel").Should().ContainSingle());
        var panel = cut.Find(".drawer-panel");
        panel.QuerySelector("h2")!.TextContent.Trim().Should().Be("Registrar verificación");
        panel.TextContent.Should().Contain("Transportes Terminator S.L. · B70005204")
            .And.Contain("Captura o PDF del registro consultado. PDF, JPG o PNG, hasta 10 MB. Obligatoria.");
        cut.Find(".drawer-pie").QuerySelectorAll("button").Select(b => b.TextContent.Trim()).Should().Contain("Guardar verificación").And.NotContain("Registrar");
    }

    [Fact]
    public async Task Eliminar_una_verificacion_nombra_el_tipo_en_la_pregunta_y_en_el_aviso()
    {
        var mediador = Montar();
        var cut = Renderizar("?pestana=supervision");
        MostrarTodoPlataformas(cut);

        cut.Find(".fila-relacion .menu-acciones-disparador").Click();
        cut.FindAll(".fila-relacion .menu-acciones-item").Single(i => i.TextContent.Trim() == "Eliminar").Click();

        var dialogo = cut.Find("[role=dialog]").TextContent;
        dialogo.Should().Contain("¿Eliminar la verificación de «Aptitud médica»?")
            .And.Contain("El semáforo volverá a calcularse con la verificación anterior, si la hay.");
        await cut.FindAll("button").Last(b => b.TextContent.Trim() == "Eliminar verificación").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<EliminarVerificacionExternaSubcontrataCommand>().Should().ContainSingle());
        Services.GetRequiredService<ToastService>().Mensajes.Should()
            .Contain(t => t.Mensaje == "Verificación de «Aptitud médica» eliminada.");
    }

    [Fact]
    public async Task Eliminar_una_verificacion_ofrece_Deshacer_que_la_restaura()
    {
        var mediador = Montar();
        var verificacion = mediador.Supervision.Centros[0].Tipos[1].UltimaVerificacion!.Id;
        var cut = Renderizar("?pestana=supervision");
        MostrarTodoPlataformas(cut);

        cut.Find(".fila-relacion .menu-acciones-disparador").Click();
        cut.FindAll(".fila-relacion .menu-acciones-item").Single(i => i.TextContent.Trim() == "Eliminar").Click();
        await cut.FindAll("button").Last(b => b.TextContent.Trim() == "Eliminar verificación").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<EliminarVerificacionExternaSubcontrataCommand>().Should().ContainSingle());

        var avisos = Services.GetRequiredService<ToastService>();
        var aviso = avisos.Mensajes.Should().ContainSingle(m => m.TextoAccion == "Deshacer").Subject;
        await cut.InvokeAsync(() => avisos.EjecutarAccionAsync(aviso.Id));

        mediador.Enviadas.OfType<RestaurarVerificacionExternaSubcontrataCommand>().Should().ContainSingle().Which.Id.Should().Be(verificacion);
        avisos.Mensajes.Should().Contain(m => m.Mensaje == "Verificación de «Aptitud médica» recuperada.");
    }

    [Fact]
    public void Al_abrir_una_verificacion_anterior_se_ve_el_vinculo_pendiente_del_Centro()
    {
        Montar(ajustar: m => m.Supervision = new SupervisionSubcontrataDto(
            [m.Supervision.Centros[0] with { ClienteRazonSocial = "Empresa A", FaltaVinculoConElCliente = true }], []));
        var cut = Renderizar("?pestana=supervision");
        MostrarTodoPlataformas(cut);

        cut.Find(".fila-relacion .menu-acciones-disparador").Click();
        cut.FindAll(".fila-relacion .menu-acciones-item").Single(i => i.TextContent.Trim() == "Editar").Click();

        cut.Find(".drawer-panel").TextContent.Should().Contain("Falta vincular la Subcontrata con el Cliente Empresa A")
            .And.Contain("Evidencia actual: captura.png");
    }

    [Fact]
    public async Task Editar_una_verificacion_abre_el_formulario_con_sus_valores_y_guarda_con_la_evidencia_que_ya_tenia()
    {
        var mediador = Montar();
        var anterior = mediador.Supervision.Centros[0].Tipos[1].UltimaVerificacion!;
        var cut = Renderizar("?pestana=supervision");
        MostrarTodoPlataformas(cut);

        cut.Find(".fila-relacion .menu-acciones-disparador").Click();
        cut.FindAll(".fila-relacion .menu-acciones-item").Single(i => i.TextContent.Trim() == "Editar").Click();

        cut.WaitForAssertion(() => cut.FindAll(".drawer-panel").Should().ContainSingle());
        var panel = cut.Find(".drawer-panel");
        panel.QuerySelector("h2")!.TextContent.Trim().Should().Be("Verificación externa");
        panel.TextContent.Should().Contain("Aptitud médica").And.Contain("Evidencia actual: captura.png");
        panel.QuerySelectorAll("select").Where(s => s.HasAttribute("disabled")).Should().HaveCount(2, "el Centro y el tipo no se cambian al editar");
        cut.Find(".drawer-pie").QuerySelectorAll("button").Select(b => b.TextContent.Trim()).Should().Contain("Eliminar verificación");

        await cut.Find(".drawer-pie").QuerySelectorAll("button").Single(b => b.TextContent.Trim() == "Guardar verificación").ClickAsync(new MouseEventArgs());

        var comando = mediador.Enviadas.OfType<ActualizarVerificacionExternaSubcontrataCommand>().Should().ContainSingle().Subject;
        comando.Id.Should().Be(anterior.Id);
        comando.Version.Should().Be(anterior.Version);
        comando.EvidenciaContenido.Should().BeNull("sin archivo nuevo se conserva la evidencia");
        mediador.Enviadas.Should().NotContain(p => p is RegistrarVerificacionExternaSubcontrataCommand, "editar no crea otra verificación");

        var avisos = Services.GetRequiredService<ToastService>();
        var aviso = avisos.Mensajes.Should().ContainSingle(m => m.TextoAccion == "Deshacer").Subject;
        await cut.InvokeAsync(() => avisos.EjecutarAccionAsync(aviso.Id));
        mediador.Enviadas.OfType<ActualizarVerificacionExternaSubcontrataCommand>().Should().HaveCount(2);
        var deshecho = mediador.Enviadas.OfType<ActualizarVerificacionExternaSubcontrataCommand>().Last();
        deshecho.Version.Should().Be(mediador.VersionGuardada);
        deshecho.FechaVerificacion.Should().Be(anterior.FechaVerificacion);
        deshecho.Resultado.Should().Be(anterior.Resultado);
        deshecho.ValidoHasta.Should().Be(anterior.ValidoHasta, "Deshacer devuelve también la validez declarada");
        deshecho.Observaciones.Should().Be(anterior.Observaciones);
    }

    [Fact]
    public async Task Editar_verificacion_con_conflicto_avisa_cierra_el_formulario_y_relee_la_supervision()
    {
        var mediador = Montar();
        mediador.ConflictoVerificacion = true;
        var cut = Renderizar("?pestana=supervision");
        MostrarTodoPlataformas(cut);
        cut.Find(".fila-relacion .menu-acciones-disparador").Click();
        cut.FindAll(".fila-relacion .menu-acciones-item").Single(i => i.TextContent.Trim() == "Editar").Click();
        var lecturasAntes = mediador.Enviadas.OfType<ObtenerSupervisionSubcontrataQuery>().Count();

        await cut.Find(".drawer-pie").QuerySelectorAll("button").Single(b => b.TextContent.Trim() == "Guardar verificación").ClickAsync(new MouseEventArgs());

        var avisos = Services.GetRequiredService<ToastService>().Mensajes;
        avisos.Should().ContainSingle(m => m.Tono == TonoToast.Error && m.Mensaje.Contains("Otra persona modificó esta verificación"));
        avisos.Should().NotContain(m => m.TextoAccion == "Deshacer");
        cut.FindAll(".drawer-panel").Should().BeEmpty("con la copia vieja el mismo conflicto se repetiría: se cierra y se relee");
        mediador.Enviadas.OfType<ObtenerSupervisionSubcontrataQuery>().Count().Should().BeGreaterThan(lecturasAntes);
    }

    [Fact]
    public async Task Deshacer_una_edicion_ya_cambiada_por_otra_persona_avisa_y_relee_la_supervision()
    {
        var mediador = Montar();
        var cut = Renderizar("?pestana=supervision");
        MostrarTodoPlataformas(cut);
        cut.Find(".fila-relacion .menu-acciones-disparador").Click();
        cut.FindAll(".fila-relacion .menu-acciones-item").Single(i => i.TextContent.Trim() == "Editar").Click();
        await cut.Find(".drawer-pie").QuerySelectorAll("button").Single(b => b.TextContent.Trim() == "Guardar verificación").ClickAsync(new MouseEventArgs());
        var avisos = Services.GetRequiredService<ToastService>();
        var aviso = avisos.Mensajes.Should().ContainSingle(m => m.TextoAccion == "Deshacer").Subject;
        mediador.ConflictoVerificacion = true;
        var lecturasAntes = mediador.Enviadas.OfType<ObtenerSupervisionSubcontrataQuery>().Count();

        await cut.InvokeAsync(() => avisos.EjecutarAccionAsync(aviso.Id));

        avisos.Mensajes.Should().Contain(m => m.Tono == TonoToast.Error && m.Mensaje.Contains("Otra persona modificó esta verificación"));
        mediador.Enviadas.OfType<ObtenerSupervisionSubcontrataQuery>().Count().Should().BeGreaterThan(lecturasAntes);
    }
    [Fact]
    public void En_Consulta_la_supervision_no_ofrece_verificar_ni_eliminar()
    {
        Montar(Roles.Consulta);

        var cut = Renderizar("?pestana=supervision");
        MostrarTodoPlataformas(cut);

        NombresDeFila(cut).Should().Equal("Formación Art. 19", "Aptitud médica");
        cut.FindAll(".fila-relacion button").Should().BeEmpty();
        cut.FindAll("a.subcontrata360-enlace").Should().ContainSingle("ver la evidencia es lectura");
    }

    // ── Nota interna ──────────────────────────────────────────────────────

    private const string NotaGuardada = "Avisar a Leire antes de pedir documentación.";

    private static IElement? TarjetaNota(IRenderedComponent<SubcontrataDetalle> cut) =>
        cut.FindAll("[data-pieza=nota-interna]").SingleOrDefault();

    /// <summary>El editor es el único diálogo abierto con ese título: los demás drawers de la página están cerrados.</summary>
    private static IElement EditorNota(IRenderedComponent<SubcontrataDetalle> cut) =>
        cut.FindAll("[role=dialog]").Single(d => d.QuerySelector("h2")?.TextContent.Trim() == "Nota interna");

    private static bool EditorNotaAbierto(IRenderedComponent<SubcontrataDetalle> cut) =>
        cut.FindAll("[role=dialog]").Any(d => d.QuerySelector("h2")?.TextContent.Trim() == "Nota interna");

    private static IRenderedComponent<SubcontrataDetalle> AbrirEditorNota(IRenderedComponent<SubcontrataDetalle> cut)
    {
        TarjetaNota(cut)!.QuerySelectorAll("button").Single(b => b.TextContent.Trim() == "Editar →").Click();
        cut.WaitForAssertion(() => EditorNotaAbierto(cut).Should().BeTrue());
        return cut;
    }

    [Fact]
    public void El_equipo_ve_la_nota_interna_al_final_del_lateral_con_su_pie()
    {
        Montar(ajustar: m => m.Detalle = Detalle(notas: NotaGuardada));

        var cut = Renderizar();

        var tarjeta = TarjetaNota(cut);
        tarjeta.Should().NotBeNull();
        tarjeta!.QuerySelector(".tarjeta-titulo")!.TextContent.Trim().Should().Be("Nota interna");
        tarjeta.TextContent.Should().Contain(NotaGuardada).And.Contain("No la ve el Cliente.");
        tarjeta.TextContent.Should().NotContain("Sin nota interna.");
        cut.Find(".cuerpo-con-lateral-lateral").LastElementChild!.GetAttribute("data-pieza")
            .Should().Be("nota-interna", "la nota cierra el lateral, tras «Información» y «Acceso al portal»");
    }

    [Fact]
    public void Sin_nota_el_equipo_ve_la_tarjeta_con_su_vacio()
    {
        Montar();

        var cut = Renderizar();

        TarjetaNota(cut)!.TextContent.Should().Contain("Sin nota interna.").And.Contain("No la ve el Cliente.");
    }

    /// <summary>
    /// El usuario de un Cliente también lee esta ficha. El servidor le responde <c>NotaInternaVisible = false</c> y la
    /// página no pinta la tarjeta, ni siquiera vacía: «Sin nota interna.» ya le diría que existe una nota del equipo.
    /// </summary>
    [Fact]
    public void A_quien_no_es_del_equipo_la_pagina_no_le_pinta_la_tarjeta_ni_vacia()
    {
        Montar(Roles.Cliente, m => m.Detalle = Detalle(notas: null, notaInternaVisible: false));

        var cut = Renderizar();

        TarjetaNota(cut).Should().BeNull();
        cut.Markup.Should().NotContain("Nota interna").And.NotContain("No la ve el Cliente.");
    }

    [Fact]
    public void Consulta_lee_la_nota_pero_no_se_le_ofrece_editarla()
    {
        Montar(Roles.Consulta, m => m.Detalle = Detalle(notas: NotaGuardada));

        var cut = Renderizar();

        var tarjeta = TarjetaNota(cut);
        tarjeta!.TextContent.Should().Contain(NotaGuardada);
        tarjeta.QuerySelectorAll("button").Should().BeEmpty();
    }

    [Fact]
    public void Editar_abre_el_editor_con_la_nota_actual_y_guardar_manda_solo_la_nota_con_la_version_leida()
    {
        var versionNueva = Guid.NewGuid();
        var mediador = Montar(ajustar: m =>
        {
            m.Detalle = Detalle(notas: NotaGuardada);
            m.DetalleTrasGuardarNota = Detalle(notas: "Ahora atiende Jon.") with { Version = versionNueva };
        });
        var cut = AbrirEditorNota(Renderizar());

        var campo = EditorNota(cut).QuerySelector("textarea")!;
        campo.TextContent.Should().Be(NotaGuardada);
        campo.Input("Ahora atiende Jon.");
        EditorNota(cut).QuerySelector(".drawer-pie .boton-primario")!.Click();

        cut.WaitForAssertion(() => EditorNotaAbierto(cut).Should().BeFalse());
        mediador.Enviadas.OfType<GuardarNotaInternaSubcontrataCommand>().Should().ContainSingle()
            .Which.Should().Be(new GuardarNotaInternaSubcontrataCommand(SubcontrataId, "Ahora atiende Jon.", Version));
        // La ficha se relee: la tarjeta enseña lo guardado y la siguiente orden lleva la versión nueva.
        TarjetaNota(cut)!.TextContent.Should().Contain("Ahora atiende Jon.").And.NotContain(NotaGuardada);
        AbrirEditorNota(cut);
        EditorNota(cut).QuerySelector("textarea")!.Input("Otra vez.");
        EditorNota(cut).QuerySelector(".drawer-pie .boton-primario")!.Click();
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<GuardarNotaInternaSubcontrataCommand>().Should().HaveCount(2));
        mediador.Enviadas.OfType<GuardarNotaInternaSubcontrataCommand>().Last().Version.Should().Be(versionNueva);
    }

    [Fact]
    public void Si_el_servidor_rechaza_la_nota_el_editor_sigue_abierto_con_el_motivo_y_lo_escrito()
    {
        var rechazo = Error.Crear("Subcontrata.NotaRechazada", "La nota no se puede guardar ahora.");
        var mediador = Montar(ajustar: m =>
        {
            m.Detalle = Detalle(notas: NotaGuardada);
            m.ResultadoNota = Result.Fallo(rechazo);
        });
        var cut = AbrirEditorNota(Renderizar());

        EditorNota(cut).QuerySelector("textarea")!.Input("Lo mío.");
        EditorNota(cut).QuerySelector(".drawer-pie .boton-primario")!.Click();

        cut.WaitForAssertion(() => EditorNota(cut).QuerySelector(".drawer-aviso")!.TextContent.Should().Contain(rechazo.Mensaje));
        mediador.Enviadas.OfType<GuardarNotaInternaSubcontrataCommand>().Should().ContainSingle();
        TarjetaNota(cut)!.TextContent.Should().Contain(NotaGuardada, "lo rechazado no se da por guardado");
    }

    /// <summary>
    /// Tras un conflicto el editor se cierra, la cabecera se relee (la tarjeta enseña la nota de la otra persona) y el
    /// texto propio queda como borrador: el usuario lo ve sobre la nota nueva antes de reaplicarlo.
    /// </summary>
    [Fact]
    public void Tras_un_conflicto_el_editor_se_cierra_y_la_nota_de_la_otra_persona_se_ve_antes_de_reaplicar()
    {
        var versionDeOtraPersona = Guid.NewGuid();
        var mediador = Montar(ajustar: m =>
        {
            m.Detalle = Detalle(notas: NotaGuardada);
            m.ResultadoNota = Result.Fallo(Error.Crear(ConcurrenciaOptimista.CodigoConflicto, "Otra persona modificó esta subcontrata mientras lo editabas."));
        });
        var cut = AbrirEditorNota(Renderizar());
        // Lo que otra persona guardó entre medias: es lo que la ficha encontrará al releer.
        mediador.Detalle = Detalle(notas: "La de otra persona.") with { Version = versionDeOtraPersona };

        EditorNota(cut).QuerySelector("textarea")!.Input("Lo mío.");
        EditorNota(cut).QuerySelector(".drawer-pie .boton-primario")!.Click();

        cut.WaitForAssertion(() => TarjetaNota(cut)!.TextContent.Should().Contain("La de otra persona."));
        cut.WaitForAssertion(() => EditorNotaAbierto(cut).Should().BeFalse());
        // Un único envío: la ficha no reenvía con la versión nueva sin que el usuario vea la nota de esa persona.
        mediador.Enviadas.OfType<GuardarNotaInternaSubcontrataCommand>().Should().HaveCount(1);

        // Al reabrir, el editor parte de la nota de la otra persona y el envío lleva la versión que ya vio.
        mediador.ResultadoNota = Result.Exito();
        AbrirEditorNota(cut);
        // El borrador propio sobrevive al conflicto: el usuario lo reaplica sobre la nota nueva, no se pierde.
        EditorNota(cut).QuerySelector("textarea")!.TextContent.Should().Be("Lo mío.");
    }

    /// <summary>La nota demasiado larga la rechaza el validador del servidor (ValidationBehavior lanza): el motivo va al campo.</summary>
    [Fact]
    public void Si_el_validador_rechaza_la_nota_el_motivo_se_ve_en_el_campo_y_el_editor_sigue_abierto()
    {
        const string motivo = "La nota interna no puede superar 2000 caracteres.";
        Montar(ajustar: m => m.ExcepcionAlGuardarNota = new FluentValidation.ValidationException(
            [new FluentValidation.Results.ValidationFailure(nameof(GuardarNotaInternaSubcontrataCommand.Notas), motivo)]));
        var cut = AbrirEditorNota(Renderizar());

        EditorNota(cut).QuerySelector("textarea")!.Input("Demasiado larga.");
        EditorNota(cut).QuerySelector(".drawer-pie .boton-primario")!.Click();

        cut.WaitForAssertion(() => EditorNota(cut).QuerySelector(".campo-mensaje-error")!.TextContent.Should().Be(motivo));
        EditorNota(cut).QuerySelectorAll(".drawer-aviso").Should().BeEmpty("el error es del campo, no del formulario");
    }

    [Fact]
    public async Task Cancelar_con_la_nota_cambiada_pregunta_antes_de_descartar_y_sin_cambios_cierra()
    {
        var mediador = Montar(ajustar: m => m.Detalle = Detalle(notas: NotaGuardada));
        var cut = AbrirEditorNota(Renderizar());

        await EditorNota(cut).QuerySelector(".drawer-pie .boton-secundario")!.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        cut.WaitForAssertion(() => EditorNotaAbierto(cut).Should().BeFalse("sin cambios no hay nada que preguntar"));

        AbrirEditorNota(cut);
        EditorNota(cut).QuerySelector("textarea")!.Input("A medio escribir.");
        await EditorNota(cut).QuerySelector(".drawer-pie .boton-secundario")!.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        cut.WaitForAssertion(() => HayBoton(cut, "Descartar cambios").Should().BeTrue());
        EditorNotaAbierto(cut).Should().BeTrue();
        mediador.Enviadas.Should().NotContain(p => p is GuardarNotaInternaSubcontrataCommand);
    }

    // ── Vocabulario de estado ─────────────────────────────────────────────

    [Theory]
    [InlineData(EstadoDocumento.Faltante, "Pendiente", TonoBadge.Peligro, TonoFila.Peligro, AccionDocumentoFicha360.Subir)]
    [InlineData(EstadoDocumento.Vencido, "Vencido", TonoBadge.Peligro, TonoFila.Peligro, AccionDocumentoFicha360.Renovar)]
    [InlineData(EstadoDocumento.EnTolerancia, "En tolerancia", TonoBadge.Tolerancia, TonoFila.Advertencia, AccionDocumentoFicha360.Renovar)]
    [InlineData(EstadoDocumento.Urgente, "Por vencer", TonoBadge.Advertencia, TonoFila.Advertencia, AccionDocumentoFicha360.Renovar)]
    [InlineData(EstadoDocumento.Proximo, "Por vencer", TonoBadge.Advertencia, null, null)]
    [InlineData(EstadoDocumento.SinConfirmar, "Sin confirmar", TonoBadge.Advertencia, null, AccionDocumentoFicha360.Confirmar)]
    [InlineData(EstadoDocumento.Vigente, "Vigente", TonoBadge.Exito, null, null)]
    [InlineData(EstadoDocumento.SinCaducidad, "Vigente", TonoBadge.Exito, null, null)]
    // Un estado que nadie ha declarado no degrada a favorable.
    [InlineData((EstadoDocumento)999, "Estado desconocido", TonoBadge.Peligro, null, null)]
    public void El_vocabulario_de_estado_de_la_ficha_declara_cada_estado(
        EstadoDocumento estado, string texto, TonoBadge tono, TonoFila? tonoFila, AccionDocumentoFicha360? accion)
    {
        EstadoDocumentoFicha360.Texto(estado).Should().Be(texto);
        EstadoDocumentoFicha360.Tono(estado).Should().Be(tono);
        EstadoDocumentoFicha360.TonoFila(estado).Should().Be(tonoFila);
        EstadoDocumentoFicha360.Accion(estado).Should().Be(accion);
    }

    // ── Contadores de estado en ?estado= ──────────────────────────────────

    private static List<string> ContadoresMarcados(IRenderedComponent<SubcontrataDetalle> cut) =>
        cut.FindAll(".filtro-estados-opcion[aria-pressed=true]").Select(b => b.TextContent.Trim()).ToList();

    [Fact]
    public void Marcar_contadores_los_deja_en_la_URL_separados_por_coma_y_Todos_quita_el_parametro()
    {
        Montar();
        var cut = Renderizar();

        // Se marcan en desorden: la URL los lleva en el orden de gravedad, para que el mismo filtro dé el mismo enlace.
        cut.FindAll(".filtro-estados-opcion").First(b => b.TextContent.StartsWith("Por vencer")).Click();
        cut.FindAll(".filtro-estados-opcion").First(b => b.TextContent.StartsWith("Vencido")).Click();

        new Uri(Navegacion.Uri).Query.Should().Be("?estado=Vencido%2CPorVencer");
        NombresDeFila(cut).Should().Equal("Víctor Vencido", "Úrsula Urgente", "Pablo Próximo");

        cut.FindAll(".filtro-estados-opcion").First(b => b.TextContent.StartsWith("Todos")).Click();

        new Uri(Navegacion.Uri).Query.Should().BeEmpty("si la URL conservara el estado, recargar lo repondría");
        NombresDeFila(cut).Should().HaveCount(5);
    }

    [Fact]
    public void Un_enlace_con_estado_abre_la_lista_filtrada_y_lo_desconocido_no_filtra()
    {
        Montar();

        var cut = Renderizar("?estado=Vencido,PorVencer,Inventado,7");

        NombresDeFila(cut).Should().Equal("Víctor Vencido", "Úrsula Urgente", "Pablo Próximo");
        ContadoresMarcados(cut).Should().Equal("Vencido · 1", "Por vencer · 2");
    }

    [Fact]
    public void Un_estado_que_no_existe_deja_la_lista_entera()
    {
        Montar();

        var cut = Renderizar("?estado=Inventado");

        NombresDeFila(cut).Should().HaveCount(5);
        ContadoresMarcados(cut).Should().Equal("Todos · 5");
    }

    [Fact]
    public void Cambiar_el_estado_desde_fuera_se_adopta_y_convive_con_la_pestana()
    {
        Montar();
        var cut = Renderizar("?estado=Vencido");
        NombresDeFila(cut).Should().Equal("Víctor Vencido");

        Navegacion.NavigateTo($"subcontratas/{SubcontrataId}?estado=Pendiente");
        cut.WaitForAssertion(() => ContadoresMarcados(cut).Should().Equal("Pendiente · 1"));

        cut.FindAll("[role=tab]").First(t => t.TextContent.StartsWith("Centros")).Click();
        new Uri(Navegacion.Uri).Query.Should().Contain("pestana=centros").And.Contain("estado=Pendiente");
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("Vigente,Vencido", "Ficha360Vencido,Ficha360Vigente")]
    [InlineData("EnTolerancia,SinConfirmar,Pendiente,PorVencer", "EnTolerancia,Ficha360Pendiente,Ficha360PorVencer,SinConfirmar")]
    [InlineData("Ficha360Vencido,Desconocido,vencido,3", "")]
    public void Las_claves_de_contador_se_leen_de_la_URL_por_su_nombre_y_lo_demas_se_descarta(string? valor, string esperadas)
    {
        var claves = EstadoDocumentoFicha360.ClavesDesdeUrl(valor);

        claves.Order(StringComparer.Ordinal).Should().Equal(esperadas.Split(',', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void Las_claves_de_contador_van_y_vuelven_de_la_URL_sin_perderse()
    {
        var todas = Enum.GetValues<EstadoDocumento>().Select(EstadoDocumentoFicha360.Clave)
            .Where(c => c != "Ficha360Desconocido").ToHashSet();

        var enUrl = EstadoDocumentoFicha360.ClavesEnUrl(todas);

        enUrl.Should().Be("Vencido,Pendiente,EnTolerancia,EnToleranciaMensual,PorVencer,SinConfirmar,Vigente");
        EstadoDocumentoFicha360.ClavesDesdeUrl(enUrl).Should().BeEquivalentTo(todas);
        EstadoDocumentoFicha360.ClavesEnUrl(new HashSet<string>()).Should().BeNull("sin contadores el parámetro desaparece de la URL");
    }

    [Fact]
    public async Task La_evidencia_de_una_verificacion_no_pasa_a_la_que_se_abre_despues()
    {
        Montar();
        var cut = Render<DrawerVerificacionExternaSubcontrata>(p => p
            .Add(x => x.SubcontrataId, SubcontrataId)
            .Add(x => x.CentrosSeleccionables, [new CentroSeleccionableDto(Guid.NewGuid(), "Nave Lugo", "Tyrell Iberia S.L.")]));
        await cut.InvokeAsync(() => cut.Instance.AbrirAsync());
        var retener = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var archivo = new ArchivoNavegadorFalso("primera.pdf", [1, 2, 3]) { Retener = retener };
        var lectura = cut.InvokeAsync(() => (Task)typeof(DrawerVerificacionExternaSubcontrata).GetMethod("ManejarEvidenciaSeleccionadaAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(cut.Instance, [new Microsoft.AspNetCore.Components.Forms.InputFileChangeEventArgs([archivo])])!);

        await cut.InvokeAsync(() => { cut.Instance.Descartar(); return cut.Instance.AbrirAsync(); });
        retener.SetResult();
        await lectura;
        cut.Render();

        cut.Markup.Should().NotContain("primera.pdf");
    }
}
