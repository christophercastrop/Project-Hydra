using System.Globalization;
using Bunit;
using CaeManager.Application.Comunicaciones.Queries.ObtenerQueHayQueHacer;
using CaeManager.Domain.Centros;
using CaeManager.Web.Features.Comunicaciones.Components;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// «Qué hay que hacer» (GD-21): cada tipo de tarea se escribe con verbo y objeto en los dos idiomas, con su fuente; sin
/// acceso no pinta nada, una lista vacía no se lee como «todo en orden», un fallo se puede reintentar y una respuesta
/// que llega tarde, de la Gestión anterior, se descarta.
/// </summary>
public class QueHayQueHacerTests : BunitContext
{
    private readonly MediatorFalso _mediador = new();

    public QueHayQueHacerTests()
    {
        Services.AddLocalization();
        Services.AddScoped<IMediator>(_ => _mediador);
    }

    private sealed class MediatorFalso : IMediator
    {
        public List<(ObtenerQueHayQueHacerQuery Consulta, CancellationToken Token)> Enviadas { get; } = [];
        public Func<ObtenerQueHayQueHacerQuery, Task<IReadOnlyList<TareaPorHacerDto>?>> Responder { get; set; } =
            _ => Task.FromResult<IReadOnlyList<TareaPorHacerDto>?>([]);

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            var consulta = request as ObtenerQueHayQueHacerQuery
                ?? throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}.");
            Enviadas.Add((consulta, cancellationToken));
            return (TResponse)(object)(await Responder(consulta))!;
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    private static readonly Guid FuenteId = Guid.CreateVersion7();
    private static readonly Guid CentroId = Guid.CreateVersion7();
    private static readonly Guid HiloId = Guid.CreateVersion7();

    /// <summary>Una tarea con todos sus nombres, como la escribe la consulta para su origen.</summary>
    private static TareaPorHacerDto Tarea(TipoTareaPorHacer tipo, string? centro = "Nave Sur", string? trabajador = "Ana Pérez",
        string? documento = "Aptitud médica", DateOnly? fecha = null, AccesoAlCentro? acceso = null)
    {
        var origen = tipo switch
        {
            TipoTareaPorHacer.ContestarMensaje or TipoTareaPorHacer.RevisarVisitaPropuesta
                or TipoTareaPorHacer.AveriguarDatosDeVisitaPropuesta or TipoTareaPorHacer.RevisarGestionPropuesta
                or TipoTareaPorHacer.AnotarVisitaPedida => OrigenTareaPorHacer.Mensaje,
            TipoTareaPorHacer.CompletarGestion => OrigenTareaPorHacer.Gestion,
            _ => OrigenTareaPorHacer.Visita
        };
        var detalle = origen == OrigenTareaPorHacer.Mensaje ? "Marta Ruiz" : centro;
        return new(tipo, new FuenteTareaPorHacer(origen, FuenteId, new DateOnly(2026, 12, 3), detalle,
                origen == OrigenTareaPorHacer.Mensaje ? HiloId : null),
            centro is null ? null : CentroId, centro, null, trabajador, null, documento, fecha, acceso);
    }

    private void Devuelve(params TareaPorHacerDto[] tareas) =>
        _mediador.Responder = _ => Task.FromResult<IReadOnlyList<TareaPorHacerDto>?>(tareas);

    private IRenderedComponent<QueHayQueHacer> Renderizar(Guid? gestionId = null) =>
        Render<QueHayQueHacer>(p => p.Add(x => x.GestionId, gestionId ?? Guid.CreateVersion7()));

    private static string Texto(IRenderedComponent<QueHayQueHacer> cut, string selector) =>
        cut.Find(selector).TextContent.Trim();

    private static void EnCultura(string idioma, Action accion)
    {
        var (cultura, interfaz) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            accion();
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (cultura, interfaz);
        }
    }

    private static readonly Dictionary<TipoTareaPorHacer, (string Es, string Ca)> Acciones = new()
    {
        [TipoTareaPorHacer.ContestarMensaje] = ("Contestar el mensaje de Marta Ruiz", "Respondre el missatge de Marta Ruiz"),
        [TipoTareaPorHacer.RevisarVisitaPropuesta] = ("Revisar la Visita propuesta en Nave Sur", "Revisar la Visita proposada a Nave Sur"),
        [TipoTareaPorHacer.AveriguarDatosDeVisitaPropuesta] =
            ("Averiguar la fecha de entrada de la Visita propuesta en Nave Sur", "Esbrinar la data d'entrada de la Visita proposada a Nave Sur"),
        [TipoTareaPorHacer.RevisarGestionPropuesta] =
            ("Revisar la Gestión propuesta de «Aptitud médica» para Ana Pérez", "Revisar la Gestió proposada de «Aptitud médica» per a Ana Pérez"),
        [TipoTareaPorHacer.AnotarVisitaPedida] = ("Anotar la Visita que pide Marta Ruiz", "Anotar la Visita que demana Marta Ruiz"),
        [TipoTareaPorHacer.AveriguarAccesoAlCentro] = ("Averiguar cómo se entra en Nave Sur", "Esbrinar com s'entra a Nave Sur"),
        [TipoTareaPorHacer.AveriguarQuienEntra] = ("Averiguar quién va a entrar en Nave Sur", "Esbrinar qui entrarà a Nave Sur"),
        [TipoTareaPorHacer.ComprobarDocumentacion] =
            ("Comprobar la documentación de la Visita a Nave Sur", "Comprovar la documentació de la Visita a Nave Sur"),
        [TipoTareaPorHacer.PedirDocumento] =
            ("Pedir el documento «Aptitud médica» de Ana Pérez", "Demanar el document «Aptitud médica» de Ana Pérez"),
        [TipoTareaPorHacer.RenovarDocumento] =
            ("Renovar el documento «Aptitud médica» de Ana Pérez", "Renovar el document «Aptitud médica» de Ana Pérez"),
        [TipoTareaPorHacer.ConfirmarVigencia] =
            ("Confirmar hasta cuándo vale el documento «Aptitud médica» de Ana Pérez", "Confirmar fins quan val el document «Aptitud médica» de Ana Pérez"),
        [TipoTareaPorHacer.CompletarGestion] =
            ("Completar la Gestión de «Aptitud médica» para Ana Pérez", "Completar la Gestió de «Aptitud médica» per a Ana Pérez"),
    };

    [Theory]
    [InlineData("es-ES")]
    [InlineData("ca-ES")]
    public void Cada_tipo_de_tarea_se_escribe_con_verbo_y_objeto_en_su_idioma(string idioma)
    {
        Acciones.Keys.Should().BeEquivalentTo(Enum.GetValues<TipoTareaPorHacer>(),
            "un tipo nuevo tiene que traer su texto en los dos idiomas");

        EnCultura(idioma, () =>
        {
            foreach (var tipo in Enum.GetValues<TipoTareaPorHacer>())
            {
                Devuelve(Tarea(tipo));
                var cut = Renderizar();

                var esperado = idioma == "es-ES" ? Acciones[tipo].Es : Acciones[tipo].Ca;
                Texto(cut, ".que-hay-que-hacer-accion").Should().Be(esperado, $"es el texto de {tipo}");
            }
        });
    }

    [Theory]
    [InlineData(TipoTareaPorHacer.RevisarVisitaPropuesta, "Revisar la Visita propuesta")]
    [InlineData(TipoTareaPorHacer.AveriguarDatosDeVisitaPropuesta, "Averiguar el Centro y la fecha de entrada de la Visita propuesta")]
    [InlineData(TipoTareaPorHacer.RevisarGestionPropuesta, "Revisar la Gestión propuesta")]
    [InlineData(TipoTareaPorHacer.PedirDocumento, "Pedir el documento «No consta» de la empresa")]
    public void Un_nombre_que_no_llega_no_se_inventa(TipoTareaPorHacer tipo, string esperado)
    {
        Devuelve(Tarea(tipo, centro: null, trabajador: null, documento: null));

        Texto(Renderizar(), ".que-hay-que-hacer-accion").Should().Be(esperado);
    }

    [Fact]
    public void Un_requisito_sin_Trabajador_es_de_la_empresa()
    {
        Devuelve(Tarea(TipoTareaPorHacer.PedirDocumento, trabajador: null, documento: "Seguro de responsabilidad civil"));

        Texto(Renderizar(), ".que-hay-que-hacer-accion").Should().Be("Pedir el documento «Seguro de responsabilidad civil» de la empresa");
    }

    [Fact]
    public void Con_la_fecha_propuesta_y_sin_Centro_se_pide_el_Centro()
    {
        Devuelve(Tarea(TipoTareaPorHacer.AveriguarDatosDeVisitaPropuesta, centro: null, fecha: new DateOnly(2026, 12, 14)));

        Texto(Renderizar(), ".que-hay-que-hacer-accion").Should().Be("Averiguar a qué Centro es la Visita propuesta");
    }

    [Theory]
    [InlineData(TipoTareaPorHacer.ContestarMensaje, "Sale del mensaje de Marta Ruiz, del 03/12/2026")]
    [InlineData(TipoTareaPorHacer.PedirDocumento, "Sale de la Visita a Nave Sur, con entrada el 03/12/2026")]
    [InlineData(TipoTareaPorHacer.CompletarGestion, "Sale de una Gestión de Nave Sur, creada el 03/12/2026")]
    public void Cada_tarea_dice_de_donde_sale(TipoTareaPorHacer tipo, string esperado)
    {
        Devuelve(Tarea(tipo));

        Texto(Renderizar(), "[data-fuente]").Should().Be(esperado);
    }

    [Fact]
    public void La_Gestion_que_se_esta_mirando_se_nombra_como_esta()
    {
        Devuelve(Tarea(TipoTareaPorHacer.CompletarGestion));

        Texto(Renderizar(gestionId: FuenteId), "[data-fuente]").Should().Be("Sale de esta Gestión, creada el 03/12/2026");
    }

    [Theory]
    [InlineData(TipoTareaPorHacer.RevisarVisitaPropuesta, "Entrada propuesta: 14/12/2026")]
    [InlineData(TipoTareaPorHacer.AveriguarDatosDeVisitaPropuesta, "Entrada propuesta: 14/12/2026")]
    [InlineData(TipoTareaPorHacer.RenovarDocumento, "Vencimiento en este Centro: 14/12/2026")]
    [InlineData(TipoTareaPorHacer.PedirDocumento, null)]
    public void La_fecha_se_rotula_segun_el_tipo_de_tarea(TipoTareaPorHacer tipo, string? esperado)
    {
        Devuelve(Tarea(tipo, fecha: new DateOnly(2026, 12, 14)));

        var cut = Renderizar();

        cut.FindAll("[data-fecha]").Select(f => f.TextContent.Trim()).Should()
            .Equal(esperado is null ? Array.Empty<string>() : [esperado]);
    }

    [Fact]
    public void El_acceso_al_Centro_dice_la_plataforma_o_el_correo_con_su_contacto()
    {
        Devuelve(
            Tarea(TipoTareaPorHacer.PedirDocumento, acceso: new AccesoAlCentro(TipoCanalGestion.Plataforma, "Nalanda", null)),
            Tarea(TipoTareaPorHacer.RenovarDocumento,
                acceso: new AccesoAlCentro(TipoCanalGestion.Email, "prl@ejemplo.test", "Luis Soler")));

        var cut = Renderizar();

        cut.FindAll("[data-acceso]").Select(a => a.TextContent.Trim()).Should()
            .Equal("Plataforma del Centro: Nalanda", "Correo del Centro: prl@ejemplo.test");
        cut.FindAll("[data-contacto]").Select(a => a.TextContent.Trim()).Should().Equal("Contacto: Luis Soler");
    }

    [Fact]
    public void Sin_acceso_conocido_no_se_nombra_ningun_destinatario()
    {
        Devuelve(Tarea(TipoTareaPorHacer.PedirDocumento));

        var cut = Renderizar();

        cut.FindAll("[data-acceso], [data-contacto]").Should().BeEmpty();
    }

    [Theory]
    [InlineData(TipoTareaPorHacer.AveriguarAccesoAlCentro, "centros", "Abrir el Centro")]
    [InlineData(TipoTareaPorHacer.AveriguarQuienEntra, "visitas", "Abrir la Visita")]
    [InlineData(TipoTareaPorHacer.ComprobarDocumentacion, "visitas", "Abrir la Visita")]
    [InlineData(TipoTareaPorHacer.PedirDocumento, "visitas", "Abrir la Visita")]
    [InlineData(TipoTareaPorHacer.RenovarDocumento, "visitas", "Abrir la Visita")]
    [InlineData(TipoTareaPorHacer.ConfirmarVigencia, "visitas", "Abrir la Visita")]
    public void La_tarea_con_destino_enlaza_a_donde_se_hace(TipoTareaPorHacer tipo, string ruta, string texto)
    {
        Devuelve(Tarea(tipo));

        var enlace = Renderizar().Find("[data-tarea] a");

        enlace.TextContent.Trim().Should().Be(texto);
        enlace.GetAttribute("href").Should().Be($"/{ruta}/{(ruta == "centros" ? CentroId : FuenteId)}");
    }

    [Theory]
    [InlineData(TipoTareaPorHacer.ContestarMensaje)]
    [InlineData(TipoTareaPorHacer.RevisarVisitaPropuesta)]
    [InlineData(TipoTareaPorHacer.AveriguarDatosDeVisitaPropuesta)]
    [InlineData(TipoTareaPorHacer.RevisarGestionPropuesta)]
    [InlineData(TipoTareaPorHacer.AnotarVisitaPedida)]
    public void La_tarea_de_un_mensaje_abre_su_conversacion_salvo_dentro_de_ella(TipoTareaPorHacer tipo)
    {
        Devuelve(Tarea(tipo));

        var enlace = Renderizar().Find("[data-tarea] a");
        enlace.TextContent.Trim().Should().Be("Abrir la conversación");
        enlace.GetAttribute("href").Should().Be($"/comunicaciones?conversacion={HiloId}");

        Render<QueHayQueHacer>(p => p.Add(x => x.ConversacionId, HiloId)).FindAll("a").Should().BeEmpty();
    }

    [Fact]
    public void Una_Gestion_no_tiene_pagina_propia_y_va_sin_enlace()
    {
        Devuelve(Tarea(TipoTareaPorHacer.CompletarGestion));

        Renderizar().FindAll("a").Should().BeEmpty();
    }

    [Fact]
    public void Una_lista_vacia_no_se_presenta_como_todo_en_orden()
    {
        Devuelve();

        Texto(Renderizar(), "[data-sin-tareas]").Should()
            .Be("Con lo que consta no sale ninguna tarea. Eso no quiere decir que todo esté en orden.");
    }

    [Fact]
    public void Sin_acceso_no_se_pinta_nada_ni_se_dice_por_que()
    {
        _mediador.Responder = _ => Task.FromResult<IReadOnlyList<TareaPorHacerDto>?>(null);

        Renderizar().Markup.Trim().Should().BeEmpty();
    }

    [Fact]
    public async Task Un_fallo_se_dice_y_se_puede_reintentar()
    {
        _mediador.Responder = _ => throw new InvalidOperationException("boom");
        var cut = Renderizar();

        Texto(cut, "[role=alert]").Should().Be("No se ha podido cargar lo que hay que hacer.");
        cut.Markup.Should().NotContain("boom");

        Devuelve(Tarea(TipoTareaPorHacer.ContestarMensaje));
        await cut.Find("button").ClickAsync();

        cut.FindAll("[role=alert]").Should().BeEmpty();
        cut.FindAll("[data-tarea]").Should().ContainSingle();
        _mediador.Enviadas.Should().HaveCount(2);
    }

    [Fact]
    public async Task Con_mas_tareas_que_el_tope_se_ven_las_primeras_y_el_total()
    {
        Devuelve(Enumerable.Range(1, 7)
            .Select(i => Tarea(TipoTareaPorHacer.PedirDocumento, documento: $"Documento {i}"))
            .ToArray());
        var cut = Renderizar();

        cut.FindAll("[data-tarea]").Should().HaveCount(5);
        Texto(cut, "[data-accion=ver-todas]").Should().Be("Ver todas (7)");

        await cut.Find("[data-accion=ver-todas]").ClickAsync();

        cut.FindAll("[data-tarea]").Should().HaveCount(7);
        Texto(cut, "[data-accion=ver-todas]").Should().Be("Ver menos");
    }

    [Fact]
    public async Task Al_cambiar_de_Gestion_la_respuesta_tardia_de_la_anterior_se_descarta()
    {
        var (primera, segunda) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var retenida = new TaskCompletionSource<IReadOnlyList<TareaPorHacerDto>?>();
        _mediador.Responder = consulta => consulta.GestionId == primera
            ? retenida.Task
            : Task.FromResult<IReadOnlyList<TareaPorHacerDto>?>([Tarea(TipoTareaPorHacer.PedirDocumento)]);
        var cut = Renderizar(gestionId: primera);

        cut.Render(p => p.Add(x => x.GestionId, segunda));
        await cut.InvokeAsync(() => retenida.SetResult([Tarea(TipoTareaPorHacer.ContestarMensaje)]));

        cut.WaitForAssertion(() => cut.FindAll("[data-tarea]").Select(t => t.GetAttribute("data-tarea"))
            .Should().Equal(nameof(TipoTareaPorHacer.PedirDocumento)));
        _mediador.Enviadas.Select(e => e.Consulta.GestionId).Should().Equal(primera, segunda);
        _mediador.Enviadas[0].Token.IsCancellationRequested.Should().BeTrue("la consulta que ya no interesa se cancela");
    }

    [Fact]
    public async Task El_fallo_tardio_de_la_Gestion_anterior_no_se_ensena_en_la_nueva()
    {
        var primera = Guid.CreateVersion7();
        var retenida = new TaskCompletionSource<IReadOnlyList<TareaPorHacerDto>?>();
        _mediador.Responder = consulta => consulta.GestionId == primera
            ? retenida.Task
            : Task.FromResult<IReadOnlyList<TareaPorHacerDto>?>([]);
        var cut = Renderizar(gestionId: primera);

        cut.Render(p => p.Add(x => x.GestionId, Guid.CreateVersion7()));
        await cut.InvokeAsync(() => retenida.SetException(new InvalidOperationException("boom")));

        cut.FindAll("[role=alert]").Should().BeEmpty();
        cut.FindAll("[data-sin-tareas]").Should().ContainSingle();
    }

    [Fact]
    public void La_lista_se_vuelve_a_leer_cuando_cambia_la_revision_y_no_antes()
    {
        var gestion = Guid.CreateVersion7();
        Devuelve();
        var cut = Render<QueHayQueHacer>(p => p.Add(x => x.GestionId, gestion).Add(x => x.Revision, DayOfWeek.Monday));

        cut.Render(p => p.Add(x => x.GestionId, gestion).Add(x => x.Revision, DayOfWeek.Monday));
        _mediador.Enviadas.Should().ContainSingle();

        cut.Render(p => p.Add(x => x.GestionId, gestion).Add(x => x.Revision, DayOfWeek.Tuesday));
        _mediador.Enviadas.Should().HaveCount(2);
    }

    [Fact]
    public void La_conversacion_viaja_a_la_consulta()
    {
        var conversacion = Guid.CreateVersion7();

        Render<QueHayQueHacer>(p => p.Add(x => x.ConversacionId, conversacion));

        _mediador.Enviadas.Should().ContainSingle().Which.Consulta.Should()
            .Be(new ObtenerQueHayQueHacerQuery(ConversacionId: conversacion));
    }
}
