using System.Security.Claims;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Centros.Queries.ObtenerDocumentacionBloqueantePendiente;
using CaeManager.Application.Common;
using CaeManager.Application.Contactos;
using CaeManager.Application.Reclamaciones;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacion;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacionPorFiltro;
using CaeManager.Application.Reclamaciones.Queries.ObtenerReclamacionAEmpresaEmpleadora;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Empresas.Components;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Pestaña «Reclamar» de Empresa 360 (<c>?pestana=reclamar</c>) contra su maqueta «Reclamacion preventiva TALVEG.dc.html».
///
/// <para>
/// <b>Lo que esto SÍ observa:</b> qué consulta llega al mediador y con qué filtros de Delegación y Oficio; que lo devuelto se pinta
/// agrupado (por Delegación, por Trabajador y por Tipo de documento) con a quién iría cada fila de grupo; los chips de estado en cliente; los
/// estados cargando, al día, vacío con filtros y error; que lo pendiente de subir sale aparte y de solo lectura; que «Reclamar» abre el
/// cajón de siempre en su revisión sin mandar ningún comando; y que Consulta ve la lista pero no los botones de reclamar.
/// </para>
///
/// <para>
/// <b>Lo que NO observa:</b> qué es reclamable de verdad, el alcance de cartera ni el envío (los prueban las consultas y comandos de
/// Application e integración), ni el aspecto (bUnit no evalúa CSS), ni la lectura de <c>?pestana=reclamar</c> de la URL (la cubre
/// <c>Empresa360PaginaTests</c>).
/// </para>
/// </summary>
public class PestanaReclamarEmpresaTests : BunitContext
{
    public PestanaReclamarEmpresaTests() => JSInterop.Mode = JSRuntimeMode.Loose;

    private static readonly Guid EmpresaId = Guid.Parse("e1e1e1e1-0000-0000-0000-000000000001");
    private static readonly Guid Cataluna = Guid.Parse("d1d1d1d1-0000-0000-0000-000000000001");
    private static readonly Guid Aragon = Guid.Parse("d2d2d2d2-0000-0000-0000-000000000002");
    private static readonly Guid Tecnico = Guid.Parse("f1f1f1f1-0000-0000-0000-000000000001");
    private static readonly Guid Jordi = Guid.Parse("a1a1a1a1-0000-0000-0000-000000000001");
    private static readonly Guid Marc = Guid.Parse("a2a2a2a2-0000-0000-0000-000000000002");
    private static readonly DateOnly Vence = new(2026, 11, 18);

    private sealed class Mediador(Func<object, Task<object?>> responder) : IMediator
    {
        public List<object> Recibidas { get; } = [];

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Recibidas.Add(request);
            return (TResponse)(await responder(request))!;
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest
        {
            Recibidas.Add(request!);
            return Task.CompletedTask;
        }

        public Task<object?> Send(object request, CancellationToken cancellationToken = default)
        {
            Recibidas.Add(request);
            return Task.FromResult<object?>(null);
        }

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    private sealed class Escenario
    {
        public IReadOnlyList<OpcionFiltroDto> Delegaciones { get; set; } = [new(Cataluna, "Cataluña"), new(Aragon, "Aragón")];

        public IReadOnlyList<OpcionFiltroDto> Oficios { get; set; } = [new(Tecnico, "Técnico")];

        public Func<ObtenerReclamacionPreventivaEmpresaQuery, Task<ReclamacionPreventivaEmpresaDto>> Preventiva { get; set; }

        public Func<IReadOnlyList<DocumentacionBloqueantePendienteDto>> PendientesDeSubir { get; set; } = () => [];

        public Escenario() => Preventiva = _ => Task.FromResult(Dto(LotesDeMuestra()));

        public ReclamacionPreventivaEmpresaDto Dto(IReadOnlyList<LoteReclamacionAgrupadoDto> lotes) => new(lotes, Delegaciones, Oficios, []);

        public Task<object?> Responder(object peticion) => peticion switch
        {
            ObtenerReclamacionPreventivaEmpresaQuery q => Comoobjeto(Preventiva(q)),
            ObtenerPendientesDeSubirAPlataformaEmpresaQuery => Task.FromResult<object?>(PendientesDeSubir()),
            _ => throw new NotSupportedException($"Petición no prevista en este test: {peticion.GetType().Name}.")
        };

        private static async Task<object?> Comoobjeto(Task<ReclamacionPreventivaEmpresaDto> tarea) => await tarea;
    }

    /// <summary>
    /// La Empresa (un documento vencido) tiene su propio lote; la Delegación de Cataluña lleva un vencido de Jordi y un por vencer de Marc;
    /// lo pendiente de otro Trabajador va a la agenda de la Empresa, que no tiene ningún contacto.
    /// </summary>
    private static IReadOnlyList<LoteReclamacionAgrupadoDto> LotesDeMuestra()
    {
        var contacto = new DestinatarioAgendaDto(Guid.NewGuid(), "Montse Puig Casals", "montse.puig@ebro.example", ["Prevención"]);
        var empresa = new LoteReclamacionAgrupadoDto(
            EmpresaId, "Obras y Estructuras del Ebro S.L.", AmbitoAplicacion.Empresa, null,
            [new DocumentoReclamableDto(Guid.NewGuid(), null, null, Guid.NewGuid(), "Certificado TGSS", Vence, EstadoDocumento.Vencido)],
            null, [new DestinatarioAgendaDto(Guid.NewGuid(), "Jon Arregi Lasa", "jon.arregi@ebro.example", [])]);
        var delegacion = new LoteReclamacionAgrupadoDto(
            EmpresaId, "Obras y Estructuras del Ebro S.L.", AmbitoAplicacion.Trabajador, DateTime.UtcNow.AddDays(-3),
            [
                new DocumentoReclamableDto(Guid.NewGuid(), Jordi, "Jordi Ferrer Vidal", Guid.NewGuid(), "Reconocimiento médico", Vence, EstadoDocumento.Vencido),
                new DocumentoReclamableDto(Guid.NewGuid(), Marc, "Marc Soler Pujol", Guid.NewGuid(), "Formación PRL", Vence, EstadoDocumento.Proximo),
            ],
            null, [contacto], null, new DestinoEmpresaEmpleadoraDto(Cataluna, "Cataluña"));
        var agenda = new LoteReclamacionAgrupadoDto(
            EmpresaId, "Obras y Estructuras del Ebro S.L.", AmbitoAplicacion.Trabajador, null, [], null, [],
            [new DocumentoPendienteDto(null, Guid.NewGuid(), "Laia Roca Serra", Guid.NewGuid(), "Información de riesgos", MotivoPendienteDeReclamacion.Ausente)],
            new DestinoEmpresaEmpleadoraDto(null, null));
        return [empresa, delegacion, agenda];
    }

    private sealed class AutorizacionPorRoles : IAuthorizationService
    {
        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, IEnumerable<IAuthorizationRequirement> requirements)
        {
            var cumple = requirements.All(r => r switch
            {
                RolesAuthorizationRequirement roles => roles.AllowedRoles.Any(user.IsInRole),
                DenyAnonymousAuthorizationRequirement => user.Identity?.IsAuthenticated == true,
                _ => true
            });

            return Task.FromResult(cumple ? AuthorizationResult.Success() : AuthorizationResult.Failed());
        }

        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, string policyName) =>
            Task.FromResult(AuthorizationResult.Success());
    }

    private sealed class TenantActualFalso : ITenantActual
    {
        public Guid? TenantId => Guid.Parse("7e7e7e7e-0000-0000-0000-000000000007");
    }

    private sealed class AntiforgeryFalso : AntiforgeryStateProvider
    {
        public override AntiforgeryRequestToken? GetAntiforgeryToken() => new("token-de-prueba", "__RequestVerificationToken");
    }

    private sealed class AutenticacionFalsa(string rol) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, rol)], "test"))));
    }

    private (IRenderedComponent<PestanaReclamarEmpresa> Cut, Mediador Mediador) Renderizar(Escenario escenario, string rol = Roles.GestorCae)
    {
        var mediador = new Mediador(escenario.Responder);
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddLocalization();
        Services.AddScoped<ToastService>();
        Services.AddScoped<AuthenticationStateProvider>(_ => new AutenticacionFalsa(rol));
        Services.AddAuthorizationCore();
        Services.AddScoped<IAuthorizationService, AutorizacionPorRoles>();
        Services.AddCascadingAuthenticationState();
        Services.AddScoped<ITenantActual, TenantActualFalso>();
        Services.AddScoped<AntiforgeryStateProvider, AntiforgeryFalso>();

        var cut = Render<PestanaReclamarEmpresa>(p => p.Add(c => c.EmpresaId, EmpresaId));
        return (cut, mediador);
    }

    private static IEnumerable<ObtenerReclamacionPreventivaEmpresaQuery> Preventivas(Mediador mediador) =>
        mediador.Recibidas.OfType<ObtenerReclamacionPreventivaEmpresaQuery>();

    private static string Texto(IElement elemento) => System.Text.RegularExpressions.Regex.Replace(elemento.TextContent, @"\s+", " ").Trim();

    /// <summary>Los grupos salen plegados: abre todos los que lo estén para poder leer sus filas.</summary>
    private static void Desplegar(IRenderedComponent<PestanaReclamarEmpresa> cut)
    {
        while (cut.FindAll(".fila-relacion-desplegar[aria-expanded=false]").FirstOrDefault() is { } cerrado)
            cerrado.Click();
    }

    /// <summary>Los títulos de los grupos de la lista, en el orden en que salen (la lista es la de la pestaña Trabajadores de Subcontrata).</summary>
    private static List<string> Titulos(IRenderedComponent<PestanaReclamarEmpresa> cut) =>
        cut.FindAll("li.fila-relacion .fila-relacion-nombre").Select(Texto).ToList();

    private static IElement FilaDeGrupo(IRenderedComponent<PestanaReclamarEmpresa> cut, string titulo) =>
        cut.FindAll("li.fila-relacion").Single(g => g.QuerySelector(".fila-relacion-nombre") is { } n && Texto(n) == titulo);

    /// <summary>Los chips de estado («Todos · 4», «Vencido · 2»…) son los de FiltroEstadosMultiple, no un desplegable nativo.</summary>
    private static IElement Chip(IRenderedComponent<PestanaReclamarEmpresa> cut, string inicio) =>
        cut.FindAll(".filtro-estados-opcion").Single(c => Texto(c).StartsWith(inicio, StringComparison.Ordinal));

    /// <summary>Abre la pastilla (Delegación, Oficio, Agrupar por) y elige una de sus opciones.</summary>
    private static void ElegirOpcion(IRenderedComponent<PestanaReclamarEmpresa> cut, string pastilla, string opcion)
    {
        cut.FindAll("button[aria-haspopup=menu]").First(b => b.GetAttribute("aria-label")!.StartsWith(pastilla, StringComparison.Ordinal)).Click();
        cut.FindAll("[role=menuitemradio]").Single(i => Texto(i) == opcion).Click();
    }

    private static bool HayPastilla(IRenderedComponent<PestanaReclamarEmpresa> cut, string pastilla) =>
        cut.FindAll("button[aria-haspopup=menu]").Any(b => b.GetAttribute("aria-label")!.StartsWith(pastilla, StringComparison.Ordinal));

    private static string Resumen(IRenderedComponent<PestanaReclamarEmpresa> cut) => Texto(cut.Find(".reclamar-empresa-resumen"));

    private static IElement Boton(IRenderedComponent<PestanaReclamarEmpresa> cut, string texto) =>
        cut.FindAll("button").Single(b => Texto(b).StartsWith(texto, StringComparison.Ordinal));

    [Fact]
    public void Pide_la_reclamacion_preventiva_de_la_Empresa_sin_filtros_y_la_pinta_agrupada_por_Delegacion()
    {
        var (cut, mediador) = Renderizar(new Escenario());

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));
        var consulta = Preventivas(mediador).Single();
        consulta.EmpresaId.Should().Be(EmpresaId);
        consulta.DelegacionEmpresaId.Should().BeNull();
        consulta.OficioEmpresaId.Should().BeNull();
        Titulos(cut).Should().Equal("Documentos de Empresa", "Delegación Cataluña", "Contactos de la Empresa");
        Desplegar(cut);
        cut.Markup.Should().Contain("Reconocimiento médico").And.Contain("Formación PRL").And.Contain("Información de riesgos");
        cut.Markup.Should().Contain("Se reclama a Montse Puig Casals").And.Contain("Reclamado hace 3 días").And.Contain("Sin reclamar");
        cut.FindAll(".reclamar-empresa-sin-contacto").Should().ContainSingle("la agenda sin contacto avisa de que no hay a quién reclamar");
    }

    [Fact]
    public void Cuenta_lo_de_la_Empresa_y_los_Trabajadores_afectados_y_ofrece_los_recuentos_por_estado()
    {
        var (cut, _) = Renderizar(new Escenario());

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));
        Resumen(cut).Should().Contain("1 Documentos de Empresa por reclamar").And.Contain("3 Trabajadores afectados");
        cut.FindAll(".filtro-estados-opcion").Select(Texto)
            .Should().Equal("Todos · 4", "Vencido · 2", "Pendiente · 1", "Por vencer · 1");
    }

    [Fact]
    public void Los_mensuales_en_tolerancia_de_Empresa_y_Trabajador_se_filtran_como_vencidos_y_conservan_el_naranja()
    {
        var escenario = new Escenario();
        var lotes = LotesDeMuestra().Select(lote => lote with
        {
            Documentos = lote.Documentos.Select(d => d.Estado == EstadoDocumento.Vencido
                ? d with { Estado = EstadoDocumento.EnToleranciaMensual }
                : d).ToList()
        }).ToList();
        escenario.Preventiva = _ => Task.FromResult(escenario.Dto(lotes));
        var (cut, _) = Renderizar(escenario);

        cut.WaitForAssertion(() => Texto(Chip(cut, "Vencido")).Should().Be("Vencido · 2"));
        Texto(Chip(cut, "Por vencer")).Should().Be("Por vencer · 1");
        Chip(cut, "Vencido").Click();
        Desplegar(cut);
        cut.Markup.Should().Contain("Certificado TGSS").And.Contain("Reconocimiento médico").And.NotContain("Formación PRL");
        cut.FindAll(".badge-tolerancia").Select(Texto).Should().Contain("Vencido · en tolerancia");
    }

    [Fact]
    public void Elegir_Delegacion_vuelve_a_pedir_con_ese_filtro_y_Oficio_tambien()
    {
        var (cut, mediador) = Renderizar(new Escenario());
        cut.WaitForAssertion(() => Preventivas(mediador).Should().HaveCount(1));

        ElegirOpcion(cut, "Delegación", "Cataluña");
        cut.WaitForAssertion(() => Preventivas(mediador).Should().HaveCount(2));
        Preventivas(mediador).Last().DelegacionEmpresaId.Should().Be(Cataluna);
        cut.WaitForAssertion(() => cut.Find("fieldset.reclamar-empresa-servidor").HasAttribute("disabled").Should().BeFalse());

        ElegirOpcion(cut, "Oficio", "Técnico");
        cut.WaitForAssertion(() => Preventivas(mediador).Should().HaveCount(3));
        Preventivas(mediador).Last().Should().Be(new ObtenerReclamacionPreventivaEmpresaQuery(EmpresaId, Cataluna, Tecnico));
        cut.WaitForAssertion(() => Boton(cut, "Quitar filtros").HasAttribute("disabled").Should().BeFalse());

        Boton(cut, "Quitar filtros").Click();
        cut.WaitForAssertion(() => Preventivas(mediador).Should().HaveCount(4));
        Preventivas(mediador).Last().Should().Be(new ObtenerReclamacionPreventivaEmpresaQuery(EmpresaId));
    }

    [Fact]
    public void El_filtro_de_estado_se_aplica_en_cliente_sin_volver_a_pedir()
    {
        var (cut, mediador) = Renderizar(new Escenario());
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));

        Chip(cut, "Por vencer").Click();
        Desplegar(cut);

        cut.Markup.Should().Contain("Formación PRL").And.NotContain("Reconocimiento médico").And.NotContain("Certificado TGSS");
        Preventivas(mediador).Should().HaveCount(1, "el estado no es un filtro de la consulta");
        Texto(cut.FindAll(".filtro-estados-opcion[aria-pressed=true]").Should().ContainSingle().Subject).Should().StartWith("Por vencer");
        cut.Markup.Should().Contain("Mostrando 1 de 4").And.NotContain("del peor estado al mejor");
    }

    [Fact]
    public void Un_chip_de_estado_alterna_el_filtro()
    {
        var (cut, _) = Renderizar(new Escenario());
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));

        Chip(cut, "Vencido").Click();
        Desplegar(cut);
        cut.Markup.Should().Contain("Reconocimiento médico").And.NotContain("Formación PRL");

        Chip(cut, "Vencido").Click();
        Desplegar(cut);
        cut.Markup.Should().Contain("Formación PRL");
    }

    [Fact]
    public void Agrupar_por_Trabajador_pone_primero_lo_de_la_Empresa_y_despues_cada_Trabajador()
    {
        var (cut, _) = Renderizar(new Escenario());
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));

        ElegirOpcion(cut, "Agrupar", "Trabajador");

        Titulos(cut).Should().Equal("Documentos de Empresa", "Jordi Ferrer Vidal", "Laia Roca Serra", "Marc Soler Pujol");
        cut.FindAll(".fila-relacion-avatar").Select(Texto).Should().Equal("JF", "LR", "MS");
        cut.FindAll(".reclamar-empresa-grupo-destino").Should().BeEmpty("el destino es de la tarjeta por Delegación, no del grupo por Trabajador");
    }

    [Fact]
    public void Agrupar_por_Tipo_de_documento_nombra_el_titular_en_cada_fila()
    {
        var (cut, _) = Renderizar(new Escenario());
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));

        ElegirOpcion(cut, "Agrupar", "Tipo de documento");
        Desplegar(cut);

        Titulos(cut)
            .Should().BeEquivalentTo("Certificado TGSS", "Reconocimiento médico", "Formación PRL", "Información de riesgos");
        cut.Markup.Should().Contain("Jordi Ferrer Vidal · Vencimiento");
    }

    [Fact]
    public void Una_Empresa_sin_Delegaciones_agrupa_por_Trabajador_lo_avisa_y_no_ofrece_el_filtro()
    {
        var (cut, _) = Renderizar(new Escenario { Delegaciones = [] });

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Esta Empresa no tiene delegaciones"));
        cut.Markup.Should().Contain("Esta Empresa no tiene delegaciones");
        HayPastilla(cut, "Delegación").Should().BeFalse("sin Delegaciones no hay filtro por Delegación");
        cut.FindAll("button[aria-haspopup=menu]").First(b => b.GetAttribute("aria-label")!.StartsWith("Agrupar", StringComparison.Ordinal)).Click();
        cut.FindAll("[role=menuitemradio]").Select(Texto).Should().Equal("Trabajador", "Tipo de documento");
        Titulos(cut).Should().Contain("Jordi Ferrer Vidal");
    }

    [Fact]
    public void Sin_nada_que_reclamar_lo_dice_sin_afirmar_que_la_Empresa_este_al_dia_y_no_ofrece_reclamar()
    {
        var (cut, _) = Renderizar(new Escenario { Preventiva = _ => Task.FromResult(new ReclamacionPreventivaEmpresaDto([], [], [], [])) });

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Nada que reclamar a esta Empresa"));
        cut.Markup.Should().NotContain("al día", "la consulta devuelve lo mismo para una Empresa fuera de la cartera: no se afirma que cumpla");
        cut.FindAll("button").Select(Texto).Should().NotContain(t => t.StartsWith("Reclamar", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Mientras_carga_pinta_el_estado_de_carga_y_no_el_al_dia()
    {
        var puerta = new TaskCompletionSource<ReclamacionPreventivaEmpresaDto>();
        var (cut, _) = Renderizar(new Escenario { Preventiva = _ => puerta.Task });

        cut.FindComponents<EstadoCargando>().Should().ContainSingle();
        cut.Markup.Should().NotContain("Nada que reclamar");

        // La puerta se abre dentro del Dispatcher del renderer: la carga que la espera capturó ese contexto, y abierta
        // desde el hilo del test su continuación se encola a la espera de un hilo del pool (la causa probable del rojo
        // de la cola, donde no llegó dentro del segundo de WaitForAssertion). Así la continuación y el render corren
        // dentro de InvokeAsync, como en AuditoriaPantallaTests.
        await cut.InvokeAsync(() => puerta.SetResult(new ReclamacionPreventivaEmpresaDto([], [], [], [])));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Nada que reclamar a esta Empresa"));
    }

    [Fact]
    public void Si_la_consulta_falla_lo_dice_sin_enseñar_la_excepcion_y_Reintentar_vuelve_a_pedirlo()
    {
        var intentos = 0;
        var (cut, mediador) = Renderizar(new Escenario
        {
            Preventiva = _ => ++intentos == 1 ? throw new InvalidOperationException("fallo de prueba") : Task.FromResult(new Escenario().Dto(LotesDeMuestra()))
        });

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("No pudimos cargar lo pendiente de esta Empresa"));
        cut.Markup.Should().NotContain("fallo de prueba");

        Boton(cut, "Reintentar").Click();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));
        Preventivas(mediador).Should().HaveCount(2);
    }

    [Fact]
    public void Con_filtros_que_no_dejan_nada_dice_nada_con_estos_filtros_y_Quitar_filtros_los_limpia()
    {
        var (cut, mediador) = Renderizar(new Escenario
        {
            Preventiva = q => Task.FromResult(new ReclamacionPreventivaEmpresaDto(
                q.DelegacionEmpresaId is null ? LotesDeMuestra() : [], [new(Cataluna, "Cataluña")], [], []))
        });
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));

        ElegirOpcion(cut, "Delegación", "Cataluña");

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Nada con estos filtros"));
        cut.Markup.Should().NotContain("Nada que reclamar a esta Empresa", "con un filtro puesto, el estado vacío es el de los filtros");
        cut.FindAll("button").First(b => Texto(b) == "Quitar filtros").Click();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));
        Preventivas(mediador).Last().DelegacionEmpresaId.Should().BeNull();
    }

    [Fact]
    public void Lo_pendiente_de_subir_sale_aparte_de_solo_lectura_y_sin_boton_de_reclamar()
    {
        var pendiente = new DocumentacionBloqueantePendienteDto(
            Guid.NewGuid(), "Planta de Martorell", Jordi, "Jordi Ferrer Vidal", Guid.NewGuid(), "Entrega de EPI",
            Situacion: SituacionDeRequisitoBloqueante.PendienteDeSubirAPlataforma);
        var (cut, mediador) = Renderizar(new Escenario { PendientesDeSubir = () => [pendiente] });

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Pendiente de subir a plataformas (1)"));
        cut.Markup.Should().Contain("Entrega de EPI").And.Contain("Jordi Ferrer Vidal · Planta de Martorell")
            .And.Contain("los sube el Gestor CAE");
        cut.Find(".reclamar-empresa-enlace").GetAttribute("href").Should().Be($"/empresas/{EmpresaId}?pestana=plataformas");
        mediador.Recibidas.OfType<ObtenerPendientesDeSubirAPlataformaEmpresaQuery>().Single().EmpresaId.Should().Be(EmpresaId);
    }

    [Fact]
    public void Si_falla_lo_pendiente_de_subir_la_reclamacion_sigue_y_se_avisa()
    {
        var (cut, _) = Renderizar(new Escenario { PendientesDeSubir = () => throw new InvalidOperationException("fallo de prueba") });

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));
        cut.Markup.Should().Contain("No se pudo cargar lo pendiente de subir a plataformas.").And.NotContain("fallo de prueba");
    }

    [Fact]
    public void Reclamar_lo_visible_abre_el_cajon_de_siempre_en_su_revision_y_no_envia_nada()
    {
        var (cut, mediador) = Renderizar(new Escenario());
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));

        Boton(cut, "Reclamar lo visible (4)").Click();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Reclamar en lote"));
        cut.Markup.Should().Contain("Enviar (", "el cajón abre ya en la revisión de los lotes, sin pedir otro filtro");
        cut.Markup.Should().NotContain("Cambiar filtro");
        mediador.Recibidas.Select(r => r.GetType().Name)
            .Should().NotContain(n => n.Contains("Enviar"), "abrir el cajón no manda ningún correo: lo manda el clic del Gestor CAE en él");
    }

    [Fact]
    public void Reclamar_un_grupo_abre_el_cajon_solo_con_ese_lote_y_con_el_filtro_de_estado_aplicado()
    {
        var (cut, _) = Renderizar(new Escenario());
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));
        Chip(cut, "Vencido").Click();

        var cabecera = FilaDeGrupo(cut, "Delegación Cataluña");
        cabecera.QuerySelectorAll("button").Single(b => Texto(b) == "Reclamar").Click();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Reclamar en lote"));
        var cajon = cut.Markup[cut.Markup.IndexOf("Reclamar en lote", StringComparison.Ordinal)..];
        cajon.Should().Contain("Reconocimiento médico").And.NotContain("Formación PRL", "el estado Vencido deja fuera lo por vencer")
            .And.NotContain("Certificado TGSS", "solo viaja el lote de la Delegación elegida");
    }

    [Fact]
    public void Un_lote_sin_destinatario_deja_su_boton_deshabilitado()
    {
        var (cut, _) = Renderizar(new Escenario());
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));

        var agenda = FilaDeGrupo(cut, "Contactos de la Empresa");
        agenda.QuerySelectorAll("button").Single(b => Texto(b) == "Reclamar").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public void Un_grupo_con_Sin_confirmar_y_Falta_de_la_misma_categoria_toma_la_insignia_y_el_tono_de_la_Falta()
    {
        // «Aaa» (Sin confirmar, ámbar) sale antes que «Zzz» (Falta, rojo) por el orden alfabético del tipo dentro de la categoría Pendiente:
        // si el grupo se quedara con la primera fila, mostraría la insignia ámbar con la fila de grupo en rojo (o al revés).
        var escenario = new Escenario();
        var mixto = new LoteReclamacionAgrupadoDto(
            EmpresaId, "Obras y Estructuras del Ebro S.L.", AmbitoAplicacion.Trabajador, null, [], null, [],
            [
                new DocumentoPendienteDto(Guid.NewGuid(), Guid.NewGuid(), "Laia Roca Serra", Guid.NewGuid(), "Aaa dudoso", MotivoPendienteDeReclamacion.SinConfirmar),
                new DocumentoPendienteDto(null, Guid.NewGuid(), "Laia Roca Serra", Guid.NewGuid(), "Zzz ausente", MotivoPendienteDeReclamacion.Ausente),
            ],
            new DestinoEmpresaEmpleadoraDto(null, null));
        escenario.Preventiva = _ => Task.FromResult(escenario.Dto([mixto]));
        var (cut, _) = Renderizar(escenario);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Contactos de la Empresa"));

        var grupo = FilaDeGrupo(cut, "Contactos de la Empresa");

        grupo.GetAttribute("data-tono").Should().Be("peligro", "la fila más grave del grupo es la Falta");
        Texto(grupo.QuerySelector("[data-pieza=pastilla]")!).Should().Be("Pendiente", "la insignia del grupo es la de la fila más grave, no la primera por orden alfabético");
    }

    [Fact]
    public void Un_grupo_solo_con_Sin_confirmar_se_pinta_ambar_en_la_fila_y_en_la_insignia()
    {
        var escenario = new Escenario();
        var soloDudoso = new LoteReclamacionAgrupadoDto(
            EmpresaId, "Obras y Estructuras del Ebro S.L.", AmbitoAplicacion.Trabajador, null, [], null, [],
            [new DocumentoPendienteDto(Guid.NewGuid(), Guid.NewGuid(), "Laia Roca Serra", Guid.NewGuid(), "Aaa dudoso", MotivoPendienteDeReclamacion.SinConfirmar)],
            new DestinoEmpresaEmpleadoraDto(null, null));
        escenario.Preventiva = _ => Task.FromResult(escenario.Dto([soloDudoso]));
        var (cut, _) = Renderizar(escenario);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Contactos de la Empresa"));

        var grupo = FilaDeGrupo(cut, "Contactos de la Empresa");

        grupo.GetAttribute("data-tono").Should().Be("advertencia", "el tono de la fila de grupo se deriva de la insignia elegida");
        Texto(grupo.QuerySelector("[data-pieza=pastilla]")!).Should().NotBe("Pendiente");
    }

    [Fact]
    public void El_boton_Reclamar_de_cada_grupo_lleva_el_titulo_del_grupo_en_su_nombre_accesible()
    {
        var (cut, _) = Renderizar(new Escenario());
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));

        var boton = FilaDeGrupo(cut, "Delegación Cataluña").QuerySelectorAll("button").Single(b => Texto(b) == "Reclamar");

        boton.GetAttribute("aria-label").Should().Be("Reclamar Delegación Cataluña");
    }

    [Fact]
    public void Sin_Delegaciones_ni_Oficios_no_se_pinta_el_bloque_de_filtros_del_servidor()
    {
        var (cut, _) = Renderizar(new Escenario { Delegaciones = [], Oficios = [] });
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Esta Empresa no tiene delegaciones"));

        cut.FindAll("fieldset.reclamar-empresa-servidor").Should().BeEmpty("un fieldset con solo su leyenda sería ruido para quien usa un lector de pantalla");
    }

    [Fact]
    public void Con_Delegaciones_se_pinta_el_bloque_de_filtros_del_servidor()
    {
        var (cut, _) = Renderizar(new Escenario());
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));

        cut.FindAll("fieldset.reclamar-empresa-servidor").Should().ContainSingle();
    }

    [Fact]
    public async Task Mientras_se_vuelve_a_pedir_no_se_puede_reclamar_porque_lo_que_se_ve_ya_no_es_lo_pedido()
    {
        var puerta = new TaskCompletionSource<ReclamacionPreventivaEmpresaDto>();
        var llamadas = 0;
        var escenario = new Escenario();
        escenario.Preventiva = _ => ++llamadas == 1 ? Task.FromResult(escenario.Dto(LotesDeMuestra())) : puerta.Task;
        var (cut, mediador) = Renderizar(escenario);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));
        Boton(cut, "Reclamar lo visible").HasAttribute("disabled").Should().BeFalse();

        ElegirOpcion(cut, "Delegación", "Aragón");

        cut.WaitForAssertion(() => Preventivas(mediador).Should().HaveCount(2));
        Boton(cut, "Reclamar lo visible").HasAttribute("disabled").Should().BeTrue("el cajón copia los lotes al abrirse");
        await Boton(cut, "Reclamar lo visible").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        cut.Markup.Should().NotContain("Reclamar en lote");

        await cut.InvokeAsync(() => puerta.SetResult(escenario.Dto(LotesDeMuestra())));
        cut.WaitForAssertion(() => Boton(cut, "Reclamar lo visible").HasAttribute("disabled").Should().BeFalse());
    }

    [Fact]
    public void Dos_Trabajadores_homonimos_son_dos_personas_en_el_recuento_y_en_los_grupos()
    {
        var otroJordi = Guid.Parse("a9a9a9a9-0000-0000-0000-000000000009");
        var lote = new LoteReclamacionAgrupadoDto(
            EmpresaId, "Obras y Estructuras del Ebro S.L.", AmbitoAplicacion.Trabajador, null,
            [
                new DocumentoReclamableDto(Guid.NewGuid(), Jordi, "Jordi Ferrer Vidal", Guid.NewGuid(), "Reconocimiento médico", Vence, EstadoDocumento.Vencido),
                new DocumentoReclamableDto(Guid.NewGuid(), otroJordi, "Jordi Ferrer Vidal", Guid.NewGuid(), "Formación en altura", Vence, EstadoDocumento.Vencido),
            ],
            null, [new DestinatarioAgendaDto(Guid.NewGuid(), "Montse Puig Casals", "montse.puig@ebro.example", [])], null,
            new DestinoEmpresaEmpleadoraDto(Cataluna, "Cataluña"));
        var escenario = new Escenario();
        escenario.Preventiva = _ => Task.FromResult(escenario.Dto([lote]));
        var (cut, _) = Renderizar(escenario);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));

        Resumen(cut).Should().Contain("2 Trabajadores afectados");
        ElegirOpcion(cut, "Agrupar", "Trabajador");

        Titulos(cut).Should().Equal("Jordi Ferrer Vidal", "Jordi Ferrer Vidal");
    }

    [Fact]
    public async Task Mientras_se_vuelve_a_pedir_los_filtros_que_piden_al_servidor_quedan_deshabilitados_y_despues_se_liberan()
    {
        var puerta = new TaskCompletionSource<ReclamacionPreventivaEmpresaDto>();
        var llamadas = 0;
        var escenario = new Escenario();
        escenario.Preventiva = _ => ++llamadas == 1 ? Task.FromResult(escenario.Dto(LotesDeMuestra())) : puerta.Task;
        var (cut, mediador) = Renderizar(escenario);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));

        ElegirOpcion(cut, "Delegación", "Cataluña");

        cut.WaitForAssertion(() => Preventivas(mediador).Should().HaveCount(2));
        var servidor = cut.Find("fieldset.reclamar-empresa-servidor");
        servidor.HasAttribute("disabled").Should().BeTrue("mientras carga no se encadenan consultas sobre el mismo contexto de datos");
        servidor.QuerySelectorAll("button[aria-haspopup=menu]").Should().HaveCount(2, "Delegación y Oficio están dentro del fieldset deshabilitado");
        cut.FindAll(".filtro-estados-opcion").Should().OnlyContain(c => !c.HasAttribute("disabled"), "el estado se filtra en cliente");
        cut.FindAll("button[aria-haspopup=menu]").Single(b => b.GetAttribute("aria-label")!.StartsWith("Agrupar", StringComparison.Ordinal))
            .HasAttribute("disabled").Should().BeFalse("agrupar tampoco pide nada al servidor");

        await cut.InvokeAsync(() => puerta.SetResult(escenario.Dto(LotesDeMuestra())));
        cut.WaitForAssertion(() => cut.Find("fieldset.reclamar-empresa-servidor").HasAttribute("disabled").Should().BeFalse());
    }

    [Fact]
    public void Mientras_se_vuelve_a_pedir_no_dice_que_ningun_documento_tiene_destinatario()
    {
        var puerta = new TaskCompletionSource<ReclamacionPreventivaEmpresaDto>();
        var llamadas = 0;
        var escenario = new Escenario();
        escenario.Preventiva = _ => ++llamadas == 1 ? Task.FromResult(escenario.Dto(LotesDeMuestra())) : puerta.Task;
        var (cut, mediador) = Renderizar(escenario);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));

        ElegirOpcion(cut, "Delegación", "Aragón");

        cut.WaitForAssertion(() => Preventivas(mediador).Should().HaveCount(2));
        cut.Markup.Should().NotContain("Ningún documento visible tiene destinatario");
    }

    [Fact]
    public void Consulta_ve_lo_que_falta_y_a_quien_se_reclamaria_pero_ningun_boton_de_reclamar()
    {
        var (cut, _) = Renderizar(new Escenario(), Roles.Consulta);

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));
        cut.Markup.Should().Contain("Montse Puig Casals");
        cut.FindAll("button").Select(Texto).Should().NotContain(t => t.StartsWith("Reclamar", StringComparison.Ordinal));
    }

    [Fact]
    public void Los_grupos_salen_plegados_con_el_recuento_en_la_cabecera_y_se_despliegan_uno_a_uno()
    {
        var (cut, _) = Renderizar(new Escenario());
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));

        cut.FindAll(".reclamar-empresa-fila").Should().BeEmpty("con cientos de documentos la lista no se acaba: todo sale plegado");
        cut.FindAll(".fila-relacion-desplegar").Should().OnlyContain(b => b.GetAttribute("aria-expanded") == "false");
        var cataluna = FilaDeGrupo(cut, "Delegación Cataluña");
        Texto(cataluna).Should().Contain("2 documentos").And.Contain("1 vencidos").And.Contain("1 por vencer");

        cataluna.QuerySelector(".fila-relacion-desplegar")!.Click();

        cut.FindAll(".reclamar-empresa-fila").Should().HaveCount(2).And.OnlyContain(f => Texto(f).Contains("Vencimiento"));
        cut.FindAll(".fila-relacion-desplegar[aria-expanded=true]").Should().ContainSingle();
    }

    [Fact]
    public void El_KPI_de_documentos_de_Empresa_cuenta_tambien_lo_que_vence_pronto_porque_la_lista_lo_enseña()
    {
        var empresa = new LoteReclamacionAgrupadoDto(
            EmpresaId, "Obras y Estructuras del Ebro S.L.", AmbitoAplicacion.Empresa, null,
            [
                new DocumentoReclamableDto(Guid.NewGuid(), null, null, Guid.NewGuid(), "Certificado TGSS", Vence, EstadoDocumento.Proximo),
                new DocumentoReclamableDto(Guid.NewGuid(), null, null, Guid.NewGuid(), "Póliza de responsabilidad civil", Vence, EstadoDocumento.Proximo),
            ],
            null, [new DestinatarioAgendaDto(Guid.NewGuid(), "Jon Arregi Lasa", "jon.arregi@ebro.example", [])]);
        var escenario = new Escenario();
        escenario.Preventiva = _ => Task.FromResult(escenario.Dto([empresa]));
        var (cut, _) = Renderizar(escenario);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Documentos de Empresa por reclamar"));

        Resumen(cut).Should().StartWith("2 Documentos de Empresa por reclamar");
        Desplegar(cut);
        cut.FindAll(".reclamar-empresa-fila").Should().HaveCount(2);
    }

    [Fact]
    public void El_documento_exigido_sin_subir_se_rotula_Pendiente_como_en_el_resto_de_la_aplicacion()
    {
        var (cut, _) = Renderizar(new Escenario());
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));

        Desplegar(cut);

        var fila = cut.FindAll(".reclamar-empresa-fila").Single(f => Texto(f).Contains("Información de riesgos"));
        Texto(fila).Should().Contain("Pendiente").And.NotContain("Falta");
    }

    [Fact]
    public void Lo_vigente_no_se_lista_ni_cuenta_porque_no_se_reclama()
    {
        var empresa = new LoteReclamacionAgrupadoDto(
            EmpresaId, "Obras y Estructuras del Ebro S.L.", AmbitoAplicacion.Empresa, null,
            [
                new DocumentoReclamableDto(Guid.NewGuid(), null, null, Guid.NewGuid(), "Certificado TGSS", Vence, EstadoDocumento.Proximo),
                new DocumentoReclamableDto(Guid.NewGuid(), null, null, Guid.NewGuid(), "Plan de Prevención", Vence, EstadoDocumento.Vigente),
            ],
            null, [new DestinatarioAgendaDto(Guid.NewGuid(), "Jon Arregi Lasa", "jon.arregi@ebro.example", [])]);
        var escenario = new Escenario();
        escenario.Preventiva = _ => Task.FromResult(escenario.Dto([empresa]));
        var (cut, _) = Renderizar(escenario);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Documentos de Empresa por reclamar"));

        Resumen(cut).Should().StartWith("1 Documentos de Empresa por reclamar");
        Desplegar(cut);
        cut.Markup.Should().Contain("Certificado TGSS").And.NotContain("Plan de Prevención");
    }

    [Fact]
    public void Un_sin_confirmar_con_plazo_de_un_Centro_se_lista_cuenta_como_pendiente_y_llega_al_cajon()
    {
        var plazoDelCentro = new DocumentoReclamableDto(
            Guid.NewGuid(), Jordi, "Jordi Ferrer Vidal", Guid.NewGuid(), "Formación en altura", Vence, EstadoDocumento.SinConfirmar);
        var lote = new LoteReclamacionAgrupadoDto(
            EmpresaId, "Obras y Estructuras del Ebro S.L.", AmbitoAplicacion.Trabajador, null, [plazoDelCentro], null,
            [new DestinatarioAgendaDto(Guid.NewGuid(), "Montse Puig Casals", "montse.puig@ebro.example", [])], null,
            new DestinoEmpresaEmpleadoraDto(Cataluna, "Cataluña"));
        var escenario = new Escenario();
        escenario.Preventiva = _ => Task.FromResult(escenario.Dto([lote]));
        var (cut, _) = Renderizar(escenario);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));

        Desplegar(cut);
        Texto(cut.FindAll(".reclamar-empresa-fila").Should().ContainSingle().Subject).Should()
            .Contain("Formación en altura").And.Contain("Sin confirmar");
        cut.FindAll("button").Select(Texto).Should().Contain(t => t.StartsWith("Pendiente") && t.EndsWith("1"));

        Boton(cut, "Reclamar lo visible (1)").Click();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Reclamar en lote"));
        cut.Markup[cut.Markup.IndexOf("Reclamar en lote", StringComparison.Ordinal)..].Should().Contain("Formación en altura");
    }

    [Fact]
    public void Reclamar_lo_visible_no_lleva_al_cajon_los_documentos_vigentes()
    {
        var empresa = new LoteReclamacionAgrupadoDto(
            EmpresaId, "Obras y Estructuras del Ebro S.L.", AmbitoAplicacion.Empresa, null,
            [
                new DocumentoReclamableDto(Guid.NewGuid(), null, null, Guid.NewGuid(), "RNT", Vence, EstadoDocumento.Vigente),
                new DocumentoReclamableDto(Guid.NewGuid(), null, null, Guid.NewGuid(), "RLC", Vence, EstadoDocumento.Vigente),
            ],
            null, [new DestinatarioAgendaDto(Guid.NewGuid(), "Jon Arregi Lasa", "jon.arregi@ebro.example", [])]);
        var trabajador = new LoteReclamacionAgrupadoDto(
            EmpresaId, "Obras y Estructuras del Ebro S.L.", AmbitoAplicacion.Trabajador, null,
            [
                new DocumentoReclamableDto(Guid.NewGuid(), Jordi, "Jordi Ferrer Vidal", Guid.NewGuid(), "Formación Art. 19", Vence, EstadoDocumento.Vigente),
                new DocumentoReclamableDto(Guid.NewGuid(), Jordi, "Jordi Ferrer Vidal", Guid.NewGuid(), "Reconocimiento médico", Vence, EstadoDocumento.Vencido),
            ],
            null, [new DestinatarioAgendaDto(Guid.NewGuid(), "Montse Puig Casals", "montse.puig@ebro.example", [])], null,
            new DestinoEmpresaEmpleadoraDto(Cataluna, "Cataluña"));
        var escenario = new Escenario();
        escenario.Preventiva = _ => Task.FromResult(escenario.Dto([empresa, trabajador]));
        var (cut, _) = Renderizar(escenario);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));

        Resumen(cut).Should().StartWith("0 Documentos de Empresa por reclamar");
        Boton(cut, "Reclamar lo visible (1)").Click();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Reclamar en lote"));
        var cajon = cut.Markup[cut.Markup.IndexOf("Reclamar en lote", StringComparison.Ordinal)..];
        cajon.Should().Contain("Reconocimiento médico")
            .And.NotContain("RNT").And.NotContain("RLC").And.NotContain("Formación Art. 19");
    }

    [Fact]
    public void Es_la_lista_de_la_pestana_Trabajadores_con_chips_y_pastillas_y_ningun_desplegable_nativo()
    {
        var (cut, _) = Renderizar(new Escenario());
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));

        cut.FindAll("select").Should().BeEmpty("los filtros son chips de estado y pastillas, no <select> nativos");
        cut.FindAll(".lista-relaciones-tarjeta").Should().NotBeEmpty("la lista va dentro de una tarjeta, como en Trabajadores");
        cut.Markup.Should().Contain("Mostrando 4 de 4").And.NotContain("del peor estado al mejor");
        Texto(cut.Find(".lista-relaciones-encabezado")).Should().Contain("Nada se envía hasta que lo revises y confirmes en el cajón.");
        cut.Markup.Should().Contain("Solo se reclama lo que falta en TALVEG", "la nota final se conserva");
    }

    [Fact]
    public void La_tolerancia_mensual_no_oculta_una_falta_roja_del_mismo_grupo()
    {
        var lotes = LotesDeMuestra();
        var delegacion = lotes[1] with
        {
            Documentos = [lotes[1].Documentos.First() with { Estado = EstadoDocumento.EnToleranciaMensual }],
            PendientesSinFecha = lotes[2].PendientesSinFecha
        };
        var escenario = new Escenario();
        escenario.Preventiva = _ => Task.FromResult(escenario.Dto([delegacion]));
        var (cut, _) = Renderizar(escenario);

        cut.WaitForAssertion(() => Texto(FilaDeGrupo(cut, "Delegación Cataluña").QuerySelector(".fila-relacion-estado")!)
            .Should().Be("Pendiente"));
        Texto(Chip(cut, "Vencido")).Should().Be("Vencido · 1");
    }

    [Fact]
    public void Cada_grupo_lleva_la_pildora_de_su_peor_estado()
    {
        var (cut, _) = Renderizar(new Escenario());
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Delegación Cataluña"));

        Texto(FilaDeGrupo(cut, "Delegación Cataluña").QuerySelector(".fila-relacion-estado")!).Should().Be("Vencido", "tiene un vencido y un por vencer");
        Texto(FilaDeGrupo(cut, "Contactos de la Empresa").QuerySelector(".fila-relacion-estado")!).Should().Be("Pendiente");
    }
}
