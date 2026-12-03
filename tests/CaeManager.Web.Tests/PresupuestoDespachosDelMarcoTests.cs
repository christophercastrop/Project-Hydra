using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Bunit;
using Bunit.TestDoubles;
using CaeManager.Application.Bandeja.Queries.ObtenerMiTrabajoAgregado;
using CaeManager.Application.Common;
using CaeManager.Application.Marco.Queries.ObtenerContextoMarco;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Services;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// R-14 del inventario de rendimiento (2026-11-30), capa local: presupuesto de despachos (Queries de MediatR) de los
/// componentes del marco que leen su contexto por <see cref="ContextoMarcoDelAmbito"/> —el menú lateral, el menú de usuario,
/// las migas y el selector de Tenant beneficiario activo— cuando se montan juntos en un mismo ámbito, como en la pasada de
/// una navegación. Es el guardián que SÍ corre en local del guardián de comandos SQL totales por navegación de
/// <c>ConsultasPorNavegacionTests</c> (E2E, solo CI): una regresión del marco que haga que cada componente vuelva a
/// despachar lo suyo, o que añada una Query por navegación, pone este test en rojo sin necesidad de PostgreSQL.
///
/// <para>
/// <b>Qué observa.</b> Cada <c>IMediator.Send</c> que sale de esos cuatro componentes (y las siete Queries que el handler
/// real de <see cref="ObtenerContextoMarcoQuery"/> compone), contado y nombrado. Dos propiedades: la lectura del
/// contexto del marco se despacha UNA vez por ámbito aunque lo pidan los cuatro, y el total no supera
/// <see cref="PresupuestoDeDespachos"/>.
/// </para>
///
/// <para>
/// <b>Qué NO observa.</b> Comandos SQL (cada despacho emite uno o varios; el presupuesto de SQL lo fija el E2E, que lee el
/// log del servidor); los componentes del marco que no leen por el contexto del ámbito (<c>CampanaAvisos</c>, las puertas
/// de términos y de aceptación contractual, el guard de <c>MainLayout</c>, <c>BuscadorGlobal</c>, <c>AsistenteIa</c>…),
/// que despachan por su cuenta y quedan fuera de esta medida; ni el circuito real (bUnit no emula SignalR ni el
/// prerenderizado: aquí no hay paso estático y paso interactivo, hay un solo ámbito).
/// </para>
/// </summary>
public class PresupuestoDespachosDelMarcoTests : BunitContext
{
    private static readonly Guid Origen = Guid.Parse("eeeeeeee-0000-0000-0000-000000000001");
    private static readonly Guid Norte = Guid.Parse("eeeeeeee-0000-0000-0000-000000000002");
    private static readonly Guid Sur = Guid.Parse("eeeeeeee-0000-0000-0000-000000000003");

    /// <summary>
    /// Techo de despachos del marco por montaje de los cuatro componentes, en un ámbito con tres Tenants beneficiarios
    /// autorizados. <b>Medido el 2026-12-01</b> con este mismo test, con el techo a 0 para que el mensaje imprimiera el
    /// desglose (FACT): 9 despachos = 1 contexto del marco + las 7 Queries que compone (la lista de Tenants beneficiarios,
    /// perfil de vocabulario, rótulos en primera persona, señal de AdminPlataforma, orden del menú, participación en la
    /// incorporación a cartera y avatar) + 1 lista de Tenants beneficiarios por papel del selector
    /// (<c>ObtenerClientesAutorizadosQuery { PorPapel = true }</c>, la que el selector despacha fuera del memo). Con
    /// el selector CERRADO no despacha «Mi trabajo» (<c>ObtenerMiTrabajoAgregadoQuery</c> solo se despacha al abrirlo: el
    /// camino de apertura NO está cubierto por este presupuesto). Margen: 0, a propósito: la medida es determinista (sin
    /// reloj ni red) y cualquier despacho nuevo del marco debe decidirse en la PR que lo añade. <b>Baja cuando bajen
    /// R-06/R-08/R-22</b> (cada Query del marco que se retire o se funda en otra); súbelo solo con la justificación en la
    /// PR de la Query nueva.
    /// </summary>
    private const int PresupuestoDeDespachos = 9;

    private sealed class Mediador : IMediator
    {
        public List<object> Pedidas { get; } = [];

        public async Task<T> Send<T>(IRequest<T> request, CancellationToken cancellationToken = default)
        {
            lock (Pedidas) Pedidas.Add(request);
            switch (request)
            {
                // El contexto del marco se compone con el handler real; las siete Queries que despacha pasan por aquí.
                case ObtenerContextoMarcoQuery:
                    return (T)(object)await ContextoMarcoDePrueba.ComponerAsync(this, cancellationToken);
                case ObtenerClientesAutorizadosQuery:
                    return (T)(object)(IReadOnlyList<ClienteAutorizadoDto>)[
                        new(Origen, "Operador de prueba", EsOrigen: true, EsGestionadoPorOperacion: false),
                        new(Norte, "Empresa Norte", EsOrigen: false, EsGestionadoPorOperacion: true, EsCarteraGestorCae: true),
                        new(Sur, "Empresa Sur", EsOrigen: false, EsGestionadoPorOperacion: true, EsCarteraGestorCae: true)];
                case ObtenerMiTrabajoAgregadoQuery:
                    return (T)(object)new MiTrabajoAgregadoDto([]);
                default:
                    // ContextoMarcoDePrueba lo convierte en el valor neutro de la Query del contexto; una Query ajena
                    // al marco que apareciera aquí rompería el montaje y haría ruido: es lo que queremos ver.
                    throw new NotSupportedException(request.GetType().Name);
            }
        }

        public Task Send<T>(T request, CancellationToken cancellationToken = default) where T : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<T> CreateStream<T>(IStreamRequest<T> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<T>(T notification, CancellationToken cancellationToken = default) where T : INotification => Task.CompletedTask;
    }

    private sealed class Usuario : ICurrentUserService
    {
        public static readonly Guid Id = Guid.Parse("eeeeeeee-0000-0000-0000-0000000000aa");
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Id);
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(Roles.GestorCae);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Origen);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private sealed class AntiforgeryFalso : AntiforgeryStateProvider
    {
        public override AntiforgeryRequestToken? GetAntiforgeryToken() => new("token-de-prueba", "__RequestVerificationToken");
    }

    private readonly Mediador _mediador = new();

    public PresupuestoDespachosDelMarcoTests()
    {
        AddBunitPersistentComponentState();
        JSInterop.Mode = JSRuntimeMode.Loose;
        // Hijo de MenuUsuario que no despacha nada y exige servicios de la Sesión Privilegiada: fuera de lo que se mide.
        ComponentFactories.AddStub<SelectorIdioma>();
        Services.AddLocalization();
        Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        var autorizacion = this.AddAuthorization();
        autorizacion.SetAuthorized("gestora@prueba").SetRoles(Roles.GestorCae);

        Services.AddSingleton<IOptions<ComunicacionesOptions>>(Options.Create(new ComunicacionesOptions { Activo = true }));
        Services.AddSingleton<IMediator>(_mediador);
        Services.AddScoped<ContextoMarcoDelAmbito>();
        Services.AddScoped<ToastService>();
        Services.AddScoped<ICurrentUserService>(_ => new Usuario());
        Services.AddScoped<IClienteActivoSeleccionado>(_ => new SeleccionEmpresaGestionadaDePrueba(Norte));
        Services.AddScoped<ITenantActual>(sp => (ITenantActual)sp.GetRequiredService<IClienteActivoSeleccionado>());
        Services.AddScoped<ILectorPapelRecordadoSelectorTenant>(_ => new SinPapeles());
        Services.AddScoped<ILectorRecientesSelectorTenant>(_ => new SinRecientes());
        Services.AddSingleton<IContadorPendientesSelectorTenant>(new ContadorPendientesSelectorTenant(TimeProvider.System));
        Services.AddScoped<AntiforgeryStateProvider, AntiforgeryFalso>();
    }

    private sealed class SinPapeles : ILectorPapelRecordadoSelectorTenant
    {
        public IReadOnlyDictionary<Guid, CaeManager.Domain.Operaciones.ServicioCae> Leer(Guid usuarioId) =>
            new Dictionary<Guid, CaeManager.Domain.Operaciones.ServicioCae>();
    }

    private sealed class SinRecientes : ILectorRecientesSelectorTenant
    {
        public IReadOnlyList<Guid> Leer(Guid usuarioId) => [];
    }

    private async Task MontarElMarcoAsync()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo("empresas");
        // Los cuatro, en el orden en que MainLayout los declara; cada uno pide el contexto en su inicialización.
        var selector = Render<SelectorClienteActivo>();
        var menu = Render<NavMenu>();
        var migas = Render<MigasPagina>();
        var usuario = Render<MenuUsuario>(p => p.Add(c => c.Nombre, "Gestora de prueba"));
        await Task.WhenAll(selector.InvokeAsync(() => { }), menu.InvokeAsync(() => { }), migas.InvokeAsync(() => { }), usuario.InvokeAsync(() => { }));
        selector.WaitForState(() => selector.FindAll(".selector-tenant-disparador").Count > 0, TimeSpan.FromSeconds(5));
        menu.FindAll("a.nav-item").Should().NotBeEmpty("el control positivo: el menú se pintó con el contexto del marco");
    }

    [Fact]
    public async Task El_contexto_del_marco_se_despacha_una_vez_por_ambito_aunque_lo_pidan_los_cuatro_componentes()
    {
        await MontarElMarcoAsync();

        _mediador.Pedidas.OfType<ObtenerContextoMarcoQuery>().Should().ContainSingle(
            "NavMenu, MenuUsuario, MigasPagina y SelectorClienteActivo comparten ContextoMarcoDelAmbito: " + Desglose());
    }

    [Fact]
    public async Task El_marco_no_supera_su_presupuesto_de_despachos()
    {
        await MontarElMarcoAsync();

        // Exacto, no «como mucho»: un despacho menos también rompe el test, para que quien retire una Query del marco
        // (R-22) baje el techo en la misma PR en vez de dejar holgura que esconda la siguiente regresión.
        _mediador.Pedidas.Count.Should().Be(PresupuestoDeDespachos,
            $"el marco despachó {_mediador.Pedidas.Count} Queries y el presupuesto es {PresupuestoDeDespachos}. Si despachó MÁS, algún " +
            "componente del marco despacha una Query más por navegación (R-14). Si despachó MENOS, se retiró una (R-22): baja " +
            $"{nameof(PresupuestoDeDespachos)} a la cifra nueva en la misma PR. Despachado: {Desglose()}");
    }

    /// <summary>
    /// Control positivo del instrumento: sin él, «no supera el presupuesto» valdría también si el mediador no viera nada
    /// (un montaje que no llega a despachar, un doble que se salta el recuento).
    /// </summary>
    [Fact]
    public async Task El_instrumento_ve_las_Queries_del_marco()
    {
        await MontarElMarcoAsync();

        _mediador.Pedidas.Select(q => q.GetType()).Should().Contain(typeof(ObtenerContextoMarcoQuery))
            .And.Contain(typeof(ObtenerClientesAutorizadosQuery))
            .And.Contain(typeof(CaeManager.Application.Tenants.Queries.ObtenerPerfilVocabularioActual.ObtenerPerfilVocabularioActualQuery));
        _mediador.Pedidas.Count.Should().BeGreaterThanOrEqualTo(8, "el contexto del marco compone siete Queries y él mismo es una");
    }

    private string Desglose() => string.Join(", ", _mediador.Pedidas
        .GroupBy(q => q.GetType().Name)
        .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
        .Select(g => $"{g.Key} x{g.Count()}"));
}
