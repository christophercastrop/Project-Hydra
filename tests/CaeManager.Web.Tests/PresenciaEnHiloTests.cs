using System.Reflection;
using System.Security.Claims;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Presencia;
using CaeManager.Application.Comunicaciones.Queries.ComprobarPresenciaEnConversacion;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Web.Features.Comunicaciones.Components;
using CaeManager.Web.Services;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Web.Tests;

public class PresenciaEnHiloTests : BunitContext
{
    private readonly PresenciaEnConversaciones _presencia = new(NullLogger<PresenciaEnConversaciones>.Instance);
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly Guid _conversacion = Guid.NewGuid();
    private readonly RelojManual _reloj = new();
    private readonly ProveedorDeSesion _sesion = new();
    private readonly TenantFijo _tenantActual;
    private readonly CoordinadorDeRelectura _coordinador;
    private readonly LectorDeHuellaDePrueba _huella;
    private readonly DirectorioRetenible _directorio;

    /// <summary>Por qué conversaciones se preguntó, en orden.</summary>
    private readonly List<Guid> _preguntas = [];

    /// <summary>Lo que responde la comprobación de acceso; por defecto, quien mira sigue pudiendo leer el hilo.</summary>
    private Func<Task<IdentidadEnConversacion?>> _acceso;

    public PresenciaEnHiloTests()
    {
        var propia = Identidad(_tenant, _usuario);
        _acceso = () => Task.FromResult<IdentidadEnConversacion?>(propia);
        _tenantActual = new TenantFijo(_tenant);
        Services.AddLocalization();
        Services.AddSingleton<IPresenciaEnConversaciones>(_presencia);
        Services.AddSingleton<ITenantActual>(_tenantActual);
        Services.AddSingleton(Mediador.Con(conversacion =>
        {
            _preguntas.Add(conversacion);
            return _acceso();
        }));
        Services.AddSingleton<AuthenticationStateProvider>(_sesion);
        Services.AddSingleton<TimeProvider>(_reloj);
        Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        // Sin base de datos, la lectura del nombre falla: la pantalla avisa igual, sin nombre.
        _directorio = new DirectorioRetenible(_tenantActual, new CaeManagerDbContext(new DbContextOptionsBuilder<CaeManagerDbContext>().Options,
            DataProtectionProvider.Create(nameof(PresenciaEnHiloTests)), _tenantActual));
        Services.AddSingleton<DirectorioUsuariosTenant>(_directorio);
        (_coordinador, _huella) = CoordinadorDePrueba.Crear(_tenantActual);
        Services.AddSingleton(_coordinador);
    }

    private IRenderedComponent<PresenciaEnHilo> Pintar(bool escribiendo = false, PresenciaEnHilo.AperturaDelHilo? apertura = null) =>
        Render<PresenciaEnHilo>(p => p.Add(x => x.ConversacionId, _conversacion).Add(x => x.Escribiendo, escribiendo).Add(x => x.Apertura, apertura));

    [Fact]
    public async Task Para_entrar_se_comprueba_antes_el_alcance_sin_la_memoria_del_circuito()
    {
        using var otra = _presencia.Entrar(Identidad(_tenant, Guid.NewGuid()), _conversacion, () => { });
        var lecturas = _huella.Lecturas.Count;

        // Lo que autorizó abrir el hilo puede seguir en la memoria del circuito: el alcance se vuelve a leer sin ella.
        _huella.Fallo = new InvalidOperationException("sin base de datos");
        var cut = Pintar();

        await SeCumpleAsync(() => _huella.Lecturas.Skip(lecturas).Should().NotBeEmpty().And.OnlyContain(descarta => descarta));
        await SeCumpleAsync(() => _coordinador.Situacion.Should().Be(SituacionDeRelectura.SinCargar));
        otra.Otras().Should().BeEmpty();
        cut.FindAll("p").Should().BeEmpty();
        _preguntas.Should().BeEmpty();
    }

    [Fact]
    public async Task Volver_a_montar_el_hilo_en_la_misma_apertura_no_deja_entrar_con_otra_identidad()
    {
        using var otra = _presencia.Entrar(Identidad(_tenant, Guid.NewGuid()), _conversacion, () => { });
        var apertura = new PresenciaEnHilo.AperturaDelHilo();
        var cut = Pintar(apertura: apertura);
        await SeCumpleAsync(() => otra.Otras().Should().ContainSingle());
        await DisposeComponentsAsync();
        otra.Otras().Should().BeEmpty("control");

        var intrusa = Guid.NewGuid();
        _acceso = () => Task.FromResult<IdentidadEnConversacion?>(Identidad(_tenant, intrusa));
        var preguntas = _preguntas.Count;
        var remontado = Pintar(apertura: apertura);
        await SeCumpleAsync(() => _preguntas.Should().HaveCount(preguntas + 1));
        await remontado.InvokeAsync(() => { });
        otra.Otras().Should().BeEmpty("la recarga no es una apertura nueva");

        // Cerrada, ni siquiera con la identidad de antes: hace falta abrir de nuevo el hilo.
        await DisposeComponentsAsync();
        _acceso = () => Task.FromResult<IdentidadEnConversacion?>(Identidad(_tenant, _usuario));
        var otraVez = Pintar(apertura: apertura);
        await otraVez.InvokeAsync(() => { });
        _preguntas.Should().HaveCount(preguntas + 1);
        otra.Otras().Should().BeEmpty();

        otraVez.Render(p => p.Add(x => x.Apertura, new PresenciaEnHilo.AperturaDelHilo()));
        await SeCumpleAsync(() => otra.Otras().Should().ContainSingle());
    }

    [Fact]
    public async Task Tras_perder_el_acceso_no_se_anuncia_que_escribe()
    {
        var anunciado = false;
        IEntradaEnConversacion? otra = null;
        otra = _presencia.Entrar(Identidad(_tenant, Guid.NewGuid()), _conversacion,
            () => anunciado |= otra!.Otras().Any(p => p.UsuarioId == _usuario && p.Escribiendo));
        using var salida = otra;
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll("p").Should().ContainSingle());

        // El acceso se retira y nadie avisa: todavía no ha tocado el ciclo.
        _acceso = () => Task.FromResult<IdentidadEnConversacion?>(null);
        cut.Render(p => p.Add(x => x.Escribiendo, true));

        await SeCumpleAsync(() => otra.Otras().Should().BeEmpty());
        anunciado.Should().BeFalse("se comprueba antes de anunciarlo, no después");
    }

    [Fact]
    public async Task Quien_entra_mientras_se_comprueba_el_acceso_no_se_ensena_con_esa_comprobacion()
    {
        var cut = Pintar();
        var lenta = new TaskCompletionSource<IdentidadEnConversacion?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _acceso = () => lenta.Task;
        var preguntas = _preguntas.Count;
        var personasPintadas = new List<int>();
        cut.OnMarkupUpdated += (_, _) => personasPintadas.Add(cut.FindAll("[role=status] p").Count);
        using var bea = _presencia.Entrar(Identidad(_tenant, Guid.NewGuid()), _conversacion, () => { });
        await SeCumpleAsync(() => _preguntas.Should().HaveCount(preguntas + 1));

        // La base ya ha respondido que sí; antes de que llegue esa respuesta entra otra persona y quien mira pierde el acceso.
        _acceso = () => Task.FromResult<IdentidadEnConversacion?>(null);
        using var carla = _presencia.Entrar(Identidad(_tenant, Guid.NewGuid()), _conversacion, () => { });
        lenta.SetResult(Identidad(_tenant, _usuario));

        await SeCumpleAsync(() => bea.Otras().Should().NotContain(p => p.UsuarioId == _usuario, "la comprobación siguiente ya no da acceso"));
        await cut.InvokeAsync(() => { });
        personasPintadas.Should().NotContain(n => n > 1, "Carla llegó después de la comprobación que autorizó esa lista");
        cut.FindAll("p").Should().BeEmpty();
    }

    [Fact]
    public void Avisa_de_quien_entra_escribe_y_se_va()
    {
        var cut = Pintar();
        cut.FindAll("p").Should().BeEmpty("quien mira no se avisa a sí mismo");

        var otra = _presencia.Entrar(Identidad(_tenant, Guid.NewGuid()), _conversacion, () => { });
        cut.WaitForAssertion(() => cut.Find("[role=status] p").TextContent.Should().Be("Otra persona también tiene abierta esta conversación."));

        otra.Escribiendo(true);
        cut.WaitForAssertion(() => cut.Find("[role=status] p").TextContent.Should().Be("Otra persona tiene una respuesta a medias en esta conversación."));

        otra.Dispose();
        cut.WaitForAssertion(() => cut.FindAll("p").Should().BeEmpty());
    }

    [Fact]
    public void El_aviso_sale_en_el_idioma_de_quien_mira_y_no_en_el_de_quien_entra()
    {
        var cut = Pintar();

        var propio = System.Globalization.CultureInfo.CurrentUICulture;
        IEntradaEnConversacion otra;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = new("ca-ES");
            otra = _presencia.Entrar(Identidad(_tenant, Guid.NewGuid()), _conversacion, () => { });
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = propio;
        }

        using (otra)
            cut.WaitForAssertion(() => cut.Find("[role=status] p").TextContent.Should().Be("Otra persona también tiene abierta esta conversación."));
    }

    [Fact]
    public async Task Dice_a_las_demas_que_se_escribe_y_al_cambiar_de_hilo_deja_el_anterior()
    {
        using var otra = _presencia.Entrar(Identidad(_tenant, Guid.NewGuid()), _conversacion, () => { });
        var cut = Pintar();
        await SeCumpleAsync(() => otra.Otras().Should().Equal(new PersonaEnConversacion(_usuario, false)));

        cut.Render(p => p.Add(x => x.Escribiendo, true));
        await SeCumpleAsync(() => otra.Otras().Should().Equal(new PersonaEnConversacion(_usuario, true)));

        var siguiente = Guid.NewGuid();
        cut.Render(p => p.Add(x => x.ConversacionId, siguiente));
        otra.Otras().Should().BeEmpty();
        cut.FindAll("p").Should().BeEmpty();
        _preguntas.First().Should().Be(_conversacion);
        await SeCumpleAsync(() => _preguntas.Last().Should().Be(siguiente, "el acceso se comprueba sobre el hilo que se abre"));
    }

    [Fact]
    public void Al_retirarse_la_seleccion_de_Tenant_beneficiario_sale_y_no_vuelve_sin_abrir_de_nuevo_el_hilo()
    {
        using var otra = _presencia.Entrar(Identidad(_tenant, Guid.NewGuid()), _conversacion, () => { });
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll("p").Should().ContainSingle());

        _tenantActual.Retirar();

        cut.WaitForAssertion(() => cut.FindAll("p").Should().BeEmpty());
        otra.Otras().Should().BeEmpty();
        _reloj.Vencer();
        otra.Otras().Should().BeEmpty("hace falta una apertura nueva");
    }

    [Fact]
    public async Task Al_desmontarse_deja_de_figurar_y_ya_no_pregunta_nada()
    {
        using var otra = _presencia.Entrar(Identidad(_tenant, Guid.NewGuid()), _conversacion, () => { });
        var cut = Pintar();
        await SeCumpleAsync(() => otra.Otras().Should().ContainSingle());

        await DisposeComponentsAsync();

        otra.Otras().Should().BeEmpty();
        var preguntas = _preguntas.Count;
        _sesion.ConOyentes.Should().BeFalse();
        _coordinador.Dispose(); // Se suscribe a lo mismo, por su cuenta.
        _tenantActual.ConOyentes.Should().BeFalse();
        otra.Escribiendo(true);
        _reloj.Vencer();
        _preguntas.Should().HaveCount(preguntas);
        otra.Otras().Should().BeEmpty();
    }

    [Fact]
    public async Task Los_cambios_que_llegan_durante_una_comprobacion_se_resuelven_con_una_sola_mas()
    {
        using var otra = _presencia.Entrar(Identidad(_tenant, Guid.NewGuid()), _conversacion, () => { });
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll("p").Should().ContainSingle());
        var conAcceso = _acceso;
        var lenta = new TaskCompletionSource<IdentidadEnConversacion?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _acceso = () => lenta.Task;
        var antes = _preguntas.Count;

        for (var i = 0; i < 10; i++) otra.Escribiendo(i % 2 == 0);
        otra.Escribiendo(true);
        _acceso = conAcceso;
        lenta.SetResult(Identidad(_tenant, _usuario));

        cut.WaitForAssertion(() => cut.Find("p").TextContent.Should().Contain("a medias"));
        await SeCumpleAsync(() => _preguntas.Should().HaveCount(antes + 2));
    }

    [Fact]
    public async Task Un_Encargo_de_administracion_que_llega_o_se_va_no_saca_del_hilo()
    {
        using var otra = _presencia.Entrar(Identidad(_tenant, Guid.NewGuid()), _conversacion, () => { });
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll("p").Should().ContainSingle());

        var propia = Identidad(_tenant, _usuario);
        _acceso = () => Task.FromResult<IdentidadEnConversacion?>(propia with { Actor = propia.Actor with { EncargoAdministracionId = Guid.NewGuid() } });
        _reloj.Vencer();

        await SeCumpleAsync(() => _preguntas.Should().HaveCountGreaterThan(1));
        cut.FindAll("p").Should().ContainSingle();
        otra.Otras().Should().ContainSingle();
    }

    [Fact]
    public void Con_el_mismo_usuario_efectivo_y_otro_actor_real_son_dos_personas()
    {
        var propia = Identidad(_tenant, _usuario);
        using var una = _presencia.Entrar(propia, _conversacion, () => { });
        using var otra = _presencia.Entrar(propia with { Actor = propia.Actor with { ActorRealUsuarioId = Guid.NewGuid() } }, _conversacion, () => { });

        una.Otras().Should().ContainSingle();
        otra.Otras().Should().ContainSingle();
    }

    [Fact]
    public void Ni_otro_Tenant_ni_otra_conversacion_se_cruzan_y_varias_pestanas_son_una_persona()
    {
        var persona = Guid.NewGuid();
        using var mira = _presencia.Entrar(Identidad(_tenant, _usuario), _conversacion, () => { });
        using var otroTenant = _presencia.Entrar(Identidad(Guid.NewGuid(), persona), _conversacion, () => { });
        using var otroHilo = _presencia.Entrar(Identidad(_tenant, persona), Guid.NewGuid(), () => { });
        mira.Otras().Should().BeEmpty();

        using var pestanaUno = _presencia.Entrar(Identidad(_tenant, persona), _conversacion, () => { });
        using var pestanaDos = _presencia.Entrar(Identidad(_tenant, persona), _conversacion, () => { });
        pestanaDos.Escribiendo(true);
        mira.Otras().Should().Equal(new PersonaEnConversacion(persona, true));
    }

    [Fact]
    public void Una_pantalla_muerta_no_impide_avisar_a_las_demas()
    {
        var avisos = 0;
        using var muerta = _presencia.Entrar(Identidad(_tenant, Guid.NewGuid()), _conversacion, () => throw new InvalidOperationException("circuito muerto"));
        using var viva = _presencia.Entrar(Identidad(_tenant, Guid.NewGuid()), _conversacion, () => avisos++);

        using var nueva = _presencia.Entrar(Identidad(_tenant, Guid.NewGuid()), _conversacion, () => { });

        avisos.Should().Be(1);
    }

    [Fact]
    public void Al_perder_el_acceso_al_hilo_deja_de_figurar_y_de_ver_a_las_demas_en_el_siguiente_ciclo()
    {
        using var otra = _presencia.Entrar(Identidad(_tenant, Guid.NewGuid()), _conversacion, () => { });
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll("p").Should().ContainSingle());

        _acceso = () => Task.FromResult<IdentidadEnConversacion?>(null);
        _reloj.Vencer();

        cut.WaitForAssertion(() => cut.FindAll("p").Should().BeEmpty());
        otra.Otras().Should().BeEmpty("quien ya no lee el hilo no figura en él");
    }

    [Fact]
    public async Task Quien_perdio_el_acceso_no_ve_a_quien_entra_despues()
    {
        var cut = Pintar();
        _acceso = () => Task.FromResult<IdentidadEnConversacion?>(null);

        using var otra = _presencia.Entrar(Identidad(_tenant, Guid.NewGuid()), _conversacion, () => { });

        await SeCumpleAsync(() => otra.Otras().Should().BeEmpty("se comprueba antes de enseñar el cambio, sin esperar al ciclo"));
        cut.FindAll("p").Should().BeEmpty();
    }

    [Fact]
    public async Task Si_no_se_puede_comprobar_el_acceso_sale_y_vuelve_cuando_se_sabe()
    {
        using var otra = _presencia.Entrar(Identidad(_tenant, Guid.NewGuid()), _conversacion, () => { });
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll("p").Should().ContainSingle());

        var conAcceso = _acceso;
        _acceso = () => Task.FromException<IdentidadEnConversacion?>(new InvalidOperationException("sin base de datos"));
        _reloj.Vencer();
        cut.WaitForAssertion(() => cut.FindAll("p").Should().BeEmpty());
        otra.Otras().Should().BeEmpty();

        _acceso = conAcceso;
        _reloj.Vencer();
        cut.WaitForAssertion(() => cut.FindAll("p").Should().ContainSingle());
    }

    public static TheoryData<string> CambiosDeIdentidad => ["usuario", "actor real", "vía de acceso", "Tenant"];

    [Theory]
    [MemberData(nameof(CambiosDeIdentidad))]
    public async Task Con_otra_identidad_sale_y_no_vuelve_hasta_abrir_de_nuevo_el_hilo(string cambio)
    {
        using var otra = _presencia.Entrar(Identidad(_tenant, Guid.NewGuid()), _conversacion, () => { });
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll("p").Should().ContainSingle());

        var propia = Identidad(_tenant, _usuario);
        var distinta = cambio switch
        {
            "usuario" => Identidad(_tenant, Guid.NewGuid()),
            "actor real" => propia with { Actor = propia.Actor with { ActorRealUsuarioId = Guid.NewGuid() } },
            "vía de acceso" => propia with { Actor = propia.Actor with { ViaAccesoId = Guid.NewGuid() } },
            _ => propia with { TenantId = Guid.NewGuid() }
        };
        var respondida = false;
        _acceso = () =>
        {
            respondida = true;
            return Task.FromResult<IdentidadEnConversacion?>(distinta);
        };
        _sesion.Cambiar();

        cut.WaitForAssertion(() => respondida.Should().BeTrue());
        cut.WaitForAssertion(() => cut.FindAll("p").Should().BeEmpty());
        otra.Otras().Should().BeEmpty();

        _acceso = () => Task.FromResult<IdentidadEnConversacion?>(propia);
        _reloj.Vencer();
        cut.Render(p => p.Add(x => x.Escribiendo, true));
        otra.Otras().Should().BeEmpty("hace falta una apertura nueva");

        cut.Render(p => p.Add(x => x.ConversacionId, Guid.NewGuid()));
        cut.Render(p => p.Add(x => x.ConversacionId, _conversacion));
        await SeCumpleAsync(() => otra.Otras().Should().Equal(new PersonaEnConversacion(_usuario, true)));
    }

    [Fact]
    public async Task Una_comprobacion_anterior_que_llega_tarde_no_devuelve_a_quien_ya_salio()
    {
        using var otra = _presencia.Entrar(Identidad(_tenant, Guid.NewGuid()), _conversacion, () => { });
        var lenta = new TaskCompletionSource<IdentidadEnConversacion?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _acceso = () => lenta.Task;
        var cut = Pintar();

        _acceso = () => Task.FromResult<IdentidadEnConversacion?>(null);
        _sesion.Cambiar();
        lenta.SetResult(Identidad(_tenant, _usuario));
        await cut.InvokeAsync(() => { });

        otra.Otras().Should().BeEmpty();
        cut.FindAll("p").Should().BeEmpty();
    }

    [Fact]
    public async Task Entradas_y_salidas_a_la_vez_dejan_solo_a_quien_sigue_dentro()
    {
        using var mira = _presencia.Entrar(Identidad(_tenant, _usuario), _conversacion, () => { });
        var personas = Enumerable.Range(0, 64).Select(_ => Guid.NewGuid()).ToArray();
        using var salida = new Barrier(personas.Length);

        // Hilos propios: con los del grupo, la barrera tardaría en reunirlos a todos.
        var entradas = await Task.WhenAll(personas.Select((persona, i) => Task.Factory.StartNew(() =>
        {
            salida.SignalAndWait();
            var entrada = _presencia.Entrar(Identidad(_tenant, persona), _conversacion, () => { });
            entrada.Escribiendo(true);
            _ = mira.Otras();
            if (i % 2 == 0) entrada.Dispose();
            return entrada;
        }, TaskCreationOptions.LongRunning)));

        mira.Otras().Should().BeEquivalentTo(personas.Where((_, i) => i % 2 != 0).Select(p => new PersonaEnConversacion(p, true)));
        foreach (var entrada in entradas) entrada.Dispose();
        mira.Otras().Should().BeEmpty();
    }

    [Fact]
    public async Task Si_el_coordinador_no_relee_por_un_aviso_sale_sin_preguntar_y_no_vuelve_en_esta_apertura()
    {
        using var otra = _presencia.Entrar(Identidad(_tenant, Guid.NewGuid()), _conversacion, () => { });
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll("p").Should().ContainSingle());
        var preguntas = _preguntas.Count;

        // El alcance ya no se puede comprobar: lo que se relee sin pedirlo no se relee.
        _huella.Fallo = new InvalidOperationException("sin base de datos");
        using var tercera = _presencia.Entrar(Identidad(_tenant, Guid.NewGuid()), _conversacion, () => { });

        await SeCumpleAsync(() => otra.Otras().Should().NotContain(p => p.UsuarioId == _usuario, "sin releer, quien mira deja de figurar"));
        cut.FindAll("p").Should().BeEmpty("ni ve a quien ya estaba ni a quien acaba de entrar");
        _preguntas.Should().HaveCount(preguntas, "la comprobación del hilo solo corre a través del coordinador");

        _huella.Fallo = null;
        var avisos = _coordinador.AvisosAnotados;
        _reloj.Vencer();
        await SeCumpleAsync(() => _coordinador.AvisosAnotados.Should().BeGreaterThan(avisos, "el ciclo ha corrido"));
        // Detrás de lo que el ciclo hubiera pedido al coordinador: si fuera a volver, ya habría vuelto.
        (await cut.InvokeAsync(() => _coordinador.ReleerAsync(() => Task.CompletedTask))).Should().BeTrue("control: el alcance ya se puede comprobar");
        await cut.InvokeAsync(() => { });
        cut.Render(p => p.Add(x => x.Escribiendo, true));
        otra.Otras().Should().NotContain(p => p.UsuarioId == _usuario, "hace falta una apertura nueva");
        _preguntas.Should().HaveCount(preguntas);
    }

    [Fact]
    public async Task Al_cambiar_la_sesion_solo_vuelve_a_preguntar_si_el_coordinador_confirma_el_alcance()
    {
        using var otra = _presencia.Entrar(Identidad(_tenant, Guid.NewGuid()), _conversacion, () => { });
        var cut = Pintar();
        cut.WaitForAssertion(() => cut.FindAll("p").Should().ContainSingle());
        var preguntas = _preguntas.Count;

        _huella.Fallo = new InvalidOperationException("sin base de datos");
        _sesion.Cambiar();

        await SeCumpleAsync(() => _coordinador.Situacion.Should().Be(SituacionDeRelectura.SinCargar));
        otra.Otras().Should().BeEmpty();
        _preguntas.Should().HaveCount(preguntas);
    }

    [Fact]
    public async Task Si_la_pagina_pierde_el_alcance_sale_en_el_acto_y_deja_de_decir_que_escribe()
    {
        using var otra = _presencia.Entrar(Identidad(_tenant, Guid.NewGuid()), _conversacion, () => { });
        var cut = Pintar();
        await SeCumpleAsync(() => otra.Otras().Should().Equal(new PersonaEnConversacion(_usuario, false)));
        var preguntas = _preguntas.Count;

        _coordinador.AlRevalidarLaSeleccion(EstadoDeLaSeleccion.Denegada);

        await SeCumpleAsync(() => otra.Otras().Should().BeEmpty("sin esperar al ciclo ni a otro aviso"));
        cut.FindAll("p").Should().BeEmpty();
        cut.Render(p => p.Add(x => x.Escribiendo, true));
        otra.Otras().Should().BeEmpty();
        _preguntas.Should().HaveCount(preguntas);
    }

    [Fact]
    public async Task Quien_entra_mientras_se_leen_los_nombres_no_se_ensena_con_la_comprobacion_anterior()
    {
        var cut = Pintar();
        var bea = Guid.NewGuid();
        var nombres = new TaskCompletionSource<IReadOnlyDictionary<Guid, string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _directorio.Respuesta = _ => nombres.Task;
        var personasPintadas = new List<int>();
        cut.OnMarkupUpdated += (_, _) => personasPintadas.Add(cut.FindAll("[role=status] p").Count);

        using var entradaDeBea = _presencia.Entrar(Identidad(_tenant, bea), _conversacion, () => { });
        await SeCumpleAsync(() => _directorio.Pedidos.Should().ContainSingle().Which.Should().Equal(bea));

        // Mientras se lee su nombre, quien mira pierde el acceso al hilo y entra otra persona.
        _acceso = () => Task.FromResult<IdentidadEnConversacion?>(null);
        using var tercera = _presencia.Entrar(Identidad(_tenant, Guid.NewGuid()), _conversacion, () => { });
        nombres.SetResult(new Dictionary<Guid, string> { [bea] = "Bea" });

        await SeCumpleAsync(() => entradaDeBea.Otras().Should().NotContain(p => p.UsuarioId == _usuario, "la comprobación siguiente ya no da acceso"));
        await cut.InvokeAsync(() => { });
        personasPintadas.Should().NotContain(n => n > 1, "la tercera persona llegó después de la comprobación que autorizó esa lista");
        cut.FindAll("p").Should().BeEmpty();
    }

    /// <summary>
    /// WaitForAssertion solo vuelve a mirar cuando el componente se dibuja, y entrar, salir o preguntar no siempre dibujan: aquí se
    /// repite la aserción hasta que se cumple.
    /// </summary>
    private static async Task SeCumpleAsync(Action asercion)
    {
        var limite = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try
            {
                asercion();
                return;
            }
            catch (Exception) when (DateTime.UtcNow < limite)
            {
                await Task.Delay(10);
            }
        }
    }

    private static IdentidadEnConversacion Identidad(Guid tenant, Guid usuario) => new(tenant, usuario, ActorAuditoria.Normal(usuario));

    /// <summary>El directorio con la lectura de nombres en manos de la prueba; sin respuesta fijada, falla como sin base de datos.</summary>
    private sealed class DirectorioRetenible(ITenantActual tenantActual, CaeManagerDbContext identidad)
        : DirectorioUsuariosTenant(null!, null!, tenantActual, new PuertaAccesoDatos(), identidad, null!)
    {
        public Func<IReadOnlyCollection<Guid>, Task<IReadOnlyDictionary<Guid, string>>>? Respuesta { get; set; }
        public List<IReadOnlyCollection<Guid>> Pedidos { get; } = [];

        public override Task<IReadOnlyDictionary<Guid, string>> ObtenerNombresVisiblesAsync(
            IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken = default)
        {
            Pedidos.Add([.. usuarioIds]);
            return Respuesta is { } respuesta ? respuesta(usuarioIds) : base.ObtenerNombresVisiblesAsync(usuarioIds, cancellationToken);
        }
    }

    public class Mediador : DispatchProxy
    {
        private Func<Guid, Task<IdentidadEnConversacion?>> _respuesta = null!;

        public static IMediator Con(Func<Guid, Task<IdentidadEnConversacion?>> respuesta)
        {
            var doble = Create<IMediator, Mediador>();
            ((Mediador)(object)doble)._respuesta = respuesta;
            return doble;
        }

        protected override object? Invoke(MethodInfo? metodo, object?[]? argumentos) =>
            argumentos?[0] is ComprobarPresenciaEnConversacionQuery peticion ? _respuesta(peticion.ConversacionId) : throw new NotSupportedException(metodo!.Name);
    }

    private sealed class ProveedorDeSesion : AuthenticationStateProvider
    {
        /// <summary>El campo del evento de la clase base: solo así se ve si alguien sigue suscrito.</summary>
        public bool ConOyentes => typeof(AuthenticationStateProvider)
            .GetField(nameof(AuthenticationStateChanged), BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(this) is not null;

        private static readonly AuthenticationState Estado = new(new ClaimsPrincipal(new ClaimsIdentity("prueba")));

        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(Estado);

        public void Cambiar() => NotifyAuthenticationStateChanged(Task.FromResult(Estado));
    }

    /// <summary>El ciclo vence cuando lo dice la prueba.</summary>
    private sealed class RelojManual : TimeProvider
    {
        private Action? _vence;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _vence = () => callback(state);
            return new Temporizador();
        }

        public void Vencer() => _vence!();

        private sealed class Temporizador : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class TenantFijo(Guid id) : ITenantActual, IAvisoSeleccionRetirada
    {
        public event Action<Guid>? TenantSeleccionadoRetirado;

        public Guid? TenantId => id;

        public bool ConOyentes => TenantSeleccionadoRetirado is not null;

        public void Retirar() => TenantSeleccionadoRetirado?.Invoke(id);
    }
}