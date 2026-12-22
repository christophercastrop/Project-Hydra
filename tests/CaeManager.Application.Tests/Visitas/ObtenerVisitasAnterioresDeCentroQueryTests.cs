using CaeManager.Application.Common;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Comunicaciones;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Visitas;
using CaeManager.Application.Visitas.Queries.ObtenerVisitasAnterioresDeCentro;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Plataforma;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Visitas;

public class ObtenerVisitasAnterioresDeCentroQueryTests
{
    private sealed class VisitasFalsas : IVisitasQueryContext
    {
        public List<Visita> Lista { get; } = [];
        public List<VisitaTrabajador> Participaciones { get; } = [];
        public IQueryable<Visita> Visitas => new TestAsyncQueryable<Visita>(Lista.AsQueryable());
        public IQueryable<VisitaTrabajador> VisitasTrabajadores => new TestAsyncQueryable<VisitaTrabajador>(Participaciones.AsQueryable());
    }

    private static ObtenerVisitasAnterioresDeCentroQueryHandler CrearHandler(
        VisitasFalsas visitas, TrabajadoresQueryContextFalso trabajadores, IAlcanceDatosService alcance,
        ComunicacionesQueryContextFalso? comunicaciones = null, IntegracionesQueryContextFalso? integraciones = null, Guid? usuario = null,
        string? rol = "GestorCae", bool moduloActivo = true, IPoliticaNotaInterna? politica = null) =>
        new(visitas, trabajadores, alcance, comunicaciones ?? new ComunicacionesQueryContextFalso(),
            integraciones ?? new IntegracionesQueryContextFalso(), new CurrentUserServiceFalso(usuario ?? Guid.NewGuid(), rol),
            new TenantActualFijo(Guid.NewGuid()), new Disponibilidad(moduloActivo), politica ?? PoliticaNotaInternaPruebas.Con(rol));

    private sealed class Disponibilidad(bool activo) : IDisponibilidadComunicaciones
    {
        public bool EstaActivo => activo;
    }

    /// <summary>Con ella pública, comparar dos respuestas diría qué Visitas nacieron de un hilo que no se puede abrir.</summary>
    [Fact]
    public void La_opcion_de_solo_con_hilo_de_origen_no_se_alcanza_desde_la_peticion_publica()
    {
        typeof(ObtenerVisitasAnterioresDeCentroQuery).GetProperties().Select(p => p.Name).Should()
            .Contain(nameof(ObtenerVisitasAnterioresDeCentroQuery.SoloRealizadas), "control: las públicas sí salen")
            .And.NotContain(nameof(ObtenerVisitasAnterioresDeCentroQuery.SoloConHiloDeOrigen));
    }

    private static Visita VisitaPasadaCon(Guid centro, Conversacion? origen)
    {
        var hoy = DiaDeNegocio.Hoy();
        var visita = new Visita(centro, hoy.AddDays(-3), hoy.AddDays(-2), null);
        if (origen is not null) visita.RegistrarOrigenSolicitud(origen.Id, DateTime.UtcNow);
        return visita;
    }

    [Fact]
    public async Task La_conversacion_de_origen_solo_viaja_si_quien_consulta_puede_abrirla()
    {
        var centro = Guid.NewGuid();
        var enCartera = Guid.NewGuid();
        var visible = new Conversacion("Acceso visible", enCartera);
        var ajena = new Conversacion("Acceso de otra cartera", Guid.NewGuid());
        var deBuzonNoVisible = Conversacion.CrearWhatsApp("+34600000000", Guid.NewGuid(), enCartera, null);
        var contexto = new VisitasFalsas();
        var conVisible = VisitaPasadaCon(centro, visible);
        var conAjena = VisitaPasadaCon(centro, ajena);
        var conBuzonNoVisible = VisitaPasadaCon(centro, deBuzonNoVisible);
        var aMano = VisitaPasadaCon(centro, null);
        contexto.Lista.AddRange([conVisible, conAjena, conBuzonNoVisible, aMano]);
        var comunicaciones = new ComunicacionesQueryContextFalso();
        comunicaciones.ListaConversaciones.AddRange([visible, ajena, deBuzonNoVisible]);
        var handler = CrearHandler(contexto, new TrabajadoresQueryContextFalso(),
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [enCartera], centroIdsVisibles: [centro]), comunicaciones);

        var porVisita = (await handler.Handle(new(centro), CancellationToken.None)).ToDictionary(v => v.Id, v => v.ConversacionOrigenId);

        porVisita.Should().HaveCount(4, "no poder abrir el hilo no oculta la Visita");
        porVisita[conVisible.Id].Should().Be(visible.Id);
        porVisita[conAjena.Id].Should().BeNull("el Cliente empresarial del hilo está fuera de la cartera");
        porVisita[conBuzonNoVisible.Id].Should().BeNull("la conexión por la que entró no existe");
        porVisita[aMano.Id].Should().BeNull();
    }

    /// <summary>Con acceso a todo, para que lo único que decida sea si entra en la bandeja.</summary>
    [Theory]
    [InlineData("GestorCae", true, true)]
    [InlineData("Consulta", true, true)]
    [InlineData("Cliente", true, false)]
    [InlineData(null, true, false)]
    [InlineData("GestorCae", false, false)]
    public async Task La_conversacion_solo_viaja_a_quien_entra_en_la_bandeja(string? rol, bool moduloActivo, bool viaja)
    {
        var centro = Guid.NewGuid();
        var conversacion = new Conversacion("Acceso", Guid.NewGuid());
        var contexto = new VisitasFalsas();
        contexto.Lista.Add(VisitaPasadaCon(centro, conversacion));
        var comunicaciones = new ComunicacionesQueryContextFalso();
        comunicaciones.ListaConversaciones.Add(conversacion);

        var visita = (await CrearHandler(contexto, new TrabajadoresQueryContextFalso(), new AlcanceDatosServiceFalso(), comunicaciones,
            rol: rol, moduloActivo: moduloActivo).Handle(new(centro), CancellationToken.None)).Should().ContainSingle().Subject;

        visita.ConversacionOrigenId.Should().Be(viaja ? conversacion.Id : null);
    }

    [Fact]
    public async Task Si_el_hilo_se_vinculo_a_otro_lleva_al_otro_y_decide_la_visibilidad_del_otro()
    {
        var centro = Guid.NewGuid();
        var enCartera = Guid.NewGuid();
        var contexto = new VisitasFalsas();
        var comunicaciones = new ComunicacionesQueryContextFalso();

        (Guid Visita, Guid Destino) Sembrar(Guid clienteDelDestino)
        {
            var origen = new Conversacion("Por mensaje", enCartera);
            var destino = new Conversacion("Por correo", clienteDelDestino);
            comunicaciones.ListaConversaciones.AddRange([origen, destino]);
            comunicaciones.ListaEventosConversacion.Add(
                new EventoConversacion(destino.Id, TipoEventoConversacion.ConversacionVinculada, origen.Id, DateTime.UtcNow.AddMinutes(1)));
            var visita = VisitaPasadaCon(centro, origen);
            contexto.Lista.Add(visita);
            return (visita.Id, destino.Id);
        }

        var visible = Sembrar(enCartera);
        var ajeno = Sembrar(Guid.NewGuid());

        var porVisita = (await CrearHandler(contexto, new TrabajadoresQueryContextFalso(),
                new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [enCartera], centroIdsVisibles: [centro]), comunicaciones)
            .Handle(new(centro), CancellationToken.None)).ToDictionary(v => v.Id, v => v.ConversacionOrigenId);

        porVisita[visible.Visita].Should().Be(visible.Destino);
        porVisita[ajeno.Visita].Should().BeNull();
    }

    /// <summary>Suplantando a alguien de la bandeja, el rol llega resuelto; la política interna falla cerrada.</summary>
    [Fact]
    public async Task En_una_impersonacion_no_viaja_aunque_el_rol_entre_en_la_bandeja()
    {
        var centro = Guid.NewGuid();
        var conversacion = new Conversacion("Acceso", Guid.NewGuid());
        var contexto = new VisitasFalsas();
        contexto.Lista.Add(VisitaPasadaCon(centro, conversacion));
        var comunicaciones = new ComunicacionesQueryContextFalso();
        comunicaciones.ListaConversaciones.Add(conversacion);
        var politica = PoliticaNotaInternaPruebas.Con("GestorCae", PoliticaNotaInternaPruebas.Sesion(CapacidadPrivilegio.Impersonacion));

        (await CrearHandler(contexto, new TrabajadoresQueryContextFalso(), new AlcanceDatosServiceFalso(), comunicaciones, politica: politica)
            .Handle(new(centro), CancellationToken.None)).Should().ContainSingle().Which.ConversacionOrigenId.Should().BeNull();
    }

    /// <summary>La política deja leer a Soporte TALVEG, pero la bandeja no: sin rol de negocio el enlace no abriría nada.</summary>
    [Fact]
    public async Task Una_Sesion_Privilegiada_sin_rol_de_negocio_no_recibe_el_enlace()
    {
        var centro = Guid.NewGuid();
        var conversacion = new Conversacion("Acceso", Guid.NewGuid());
        var contexto = new VisitasFalsas();
        contexto.Lista.Add(VisitaPasadaCon(centro, conversacion));
        var comunicaciones = new ComunicacionesQueryContextFalso();
        comunicaciones.ListaConversaciones.Add(conversacion);
        var politica = PoliticaNotaInternaPruebas.Con(null, PoliticaNotaInternaPruebas.Sesion(CapacidadPrivilegio.SoporteLectura));
        (await politica.PuedeLeerAsync()).Should().BeTrue("control: lo que cierra aquí es el rol");

        (await CrearHandler(contexto, new TrabajadoresQueryContextFalso(), new AlcanceDatosServiceFalso(), comunicaciones, rol: null, politica: politica)
            .Handle(new(centro), CancellationToken.None)).Should().ContainSingle().Which.ConversacionOrigenId.Should().BeNull();
    }

    /// <summary>El hilo se vinculó a otro, se reabrió y de él nació otra Visita: cada una tiene sus mensajes en un sitio.</summary>
    [Fact]
    public async Task Dos_Visitas_del_mismo_hilo_se_resuelven_cada_una_con_su_fecha()
    {
        var centro = Guid.NewGuid();
        var (origen, destino) = (new Conversacion("Origen", Guid.NewGuid()), new Conversacion("Destino", Guid.NewGuid()));
        var comunicaciones = new ComunicacionesQueryContextFalso();
        comunicaciones.ListaConversaciones.AddRange([origen, destino]);
        comunicaciones.ListaEventosConversacion.Add(new EventoConversacion(
            destino.Id, TipoEventoConversacion.ConversacionVinculada, origen.Id, DateTime.UtcNow.AddMinutes(-30)));
        var (antigua, reciente) = (VisitaPasadaCon(centro, origen), VisitaPasadaCon(centro, origen));
        typeof(EntidadBase).GetProperty(nameof(EntidadBase.CreadoEnUtc))!.SetValue(antigua, DateTime.UtcNow.AddMinutes(-60));
        var contexto = new VisitasFalsas();
        contexto.Lista.AddRange([antigua, reciente]);

        var porVisita = (await CrearHandler(contexto, new TrabajadoresQueryContextFalso(), new AlcanceDatosServiceFalso(), comunicaciones)
            .Handle(new(centro), CancellationToken.None)).ToDictionary(v => v.Id, v => v.ConversacionOrigenId);

        porVisita[antigua.Id].Should().Be(destino.Id);
        porVisita[reciente.Id].Should().Be(origen.Id);
    }

    /// <summary>Cadena de <paramref name="vinculos"/> hilos seguidos tras la Visita.</summary>
    [Theory]
    [InlineData(ConversacionAbribleDeVisita.MaximoVinculos - 1, true)]
    [InlineData(ConversacionAbribleDeVisita.MaximoVinculos, false)]
    [InlineData(ConversacionAbribleDeVisita.MaximoVinculos + 3, false)]
    public async Task Al_llegar_al_tope_de_vinculos_no_enlaza_ningun_hilo(int vinculos, bool enlaza)
    {
        var centro = Guid.NewGuid();
        var hilos = Enumerable.Range(0, vinculos + 1).Select(i => new Conversacion($"Hilo {i}", Guid.NewGuid())).ToList();
        var comunicaciones = new ComunicacionesQueryContextFalso();
        comunicaciones.ListaConversaciones.AddRange(hilos);
        for (var i = 0; i < vinculos; i++)
            comunicaciones.ListaEventosConversacion.Add(new EventoConversacion(
                hilos[i + 1].Id, TipoEventoConversacion.ConversacionVinculada, hilos[i].Id, DateTime.UtcNow.AddMinutes(i + 1)));
        var contexto = new VisitasFalsas();
        contexto.Lista.Add(VisitaPasadaCon(centro, hilos[0]));

        (await CrearHandler(contexto, new TrabajadoresQueryContextFalso(), new AlcanceDatosServiceFalso(), comunicaciones)
                .Handle(new(centro), CancellationToken.None)).Should().ContainSingle()
            .Which.ConversacionOrigenId.Should().Be(enlaza ? hilos[^1].Id : null);
    }

    [Fact]
    public async Task Con_dos_destinos_a_la_vez_o_con_el_destino_eliminado_no_enlaza_ningun_hilo()
    {
        var centro = Guid.NewGuid();
        var (a, b, c) = (new Conversacion("A", Guid.NewGuid()), new Conversacion("B", Guid.NewGuid()), new Conversacion("C", Guid.NewGuid()));
        var comunicaciones = new ComunicacionesQueryContextFalso();
        comunicaciones.ListaConversaciones.AddRange([a, b, c]);
        var contexto = new VisitasFalsas();
        contexto.Lista.Add(VisitaPasadaCon(centro, a));
        var fecha = DateTime.UtcNow.AddMinutes(10);
        void Vincular(Conversacion destino) => comunicaciones.ListaEventosConversacion.Add(
            new EventoConversacion(destino.Id, TipoEventoConversacion.ConversacionVinculada, a.Id, fecha));
        async Task<Guid?> DestinoAsync() => (await CrearHandler(contexto, new TrabajadoresQueryContextFalso(), new AlcanceDatosServiceFalso(), comunicaciones)
            .Handle(new(centro), CancellationToken.None)).Should().ContainSingle().Subject.ConversacionOrigenId;

        Vincular(b);
        Vincular(b);
        (await DestinoAsync()).Should().Be(b.Id, "dos registros del mismo destino no son ambiguos");

        Vincular(c);
        (await DestinoAsync()).Should().BeNull("no se sabe cuál de los dos se llevó los mensajes");

        comunicaciones.ListaEventosConversacion.Clear();
        Vincular(b);
        comunicaciones.ListaConversaciones.Remove(b);
        (await DestinoAsync()).Should().BeNull("ni el eliminado ni el de origen, que ya no tiene los mensajes");
    }

    /// <summary>A se vinculó antes de la Visita (se llevó otros mensajes), y después a B; B se vinculó a C.</summary>
    [Fact]
    public async Task Sigue_los_vinculos_posteriores_a_la_Visita_hasta_el_hilo_que_tiene_hoy_los_mensajes()
    {
        var centro = Guid.NewGuid();
        var (a, anterior, b, c) = (new Conversacion("A", Guid.NewGuid()), new Conversacion("Anterior", Guid.NewGuid()),
            new Conversacion("B", Guid.NewGuid()), new Conversacion("C", Guid.NewGuid()));
        var comunicaciones = new ComunicacionesQueryContextFalso();
        comunicaciones.ListaConversaciones.AddRange([a, anterior, b, c]);
        var contexto = new VisitasFalsas();
        contexto.Lista.Add(VisitaPasadaCon(centro, a));
        void Vincular(Conversacion origen, Conversacion destino, int minutos) => comunicaciones.ListaEventosConversacion.Add(
            new EventoConversacion(destino.Id, TipoEventoConversacion.ConversacionVinculada, origen.Id, DateTime.UtcNow.AddMinutes(minutos)));
        async Task<Guid?> DestinoAsync() => (await CrearHandler(contexto, new TrabajadoresQueryContextFalso(), new AlcanceDatosServiceFalso(), comunicaciones)
            .Handle(new(centro), CancellationToken.None)).Should().ContainSingle().Subject.ConversacionOrigenId;

        Vincular(a, anterior, -60);
        (await DestinoAsync()).Should().Be(a.Id, "los mensajes de la Visita llegaron después de ese vínculo");

        Vincular(b, c, 20);
        Vincular(a, b, 10);
        (await DestinoAsync()).Should().Be(c.Id);

        Vincular(c, a, 30);
        (await DestinoAsync()).Should().Be(a.Id, "un ciclo termina");
    }

    /// <summary>A se vinculó a B, se reabrió y se vinculó a C: los mensajes de la Visita se fueron con el primero.</summary>
    [Fact]
    public async Task De_dos_vinculos_posteriores_cuenta_el_primero_y_un_empate_de_fecha_en_ciclo_termina()
    {
        var centro = Guid.NewGuid();
        var (a, b, c) = (new Conversacion("A", Guid.NewGuid()), new Conversacion("B", Guid.NewGuid()), new Conversacion("C", Guid.NewGuid()));
        var comunicaciones = new ComunicacionesQueryContextFalso();
        comunicaciones.ListaConversaciones.AddRange([a, b, c]);
        var contexto = new VisitasFalsas();
        contexto.Lista.Add(VisitaPasadaCon(centro, a));
        var fecha = DateTime.UtcNow.AddMinutes(10);
        void Vincular(Conversacion origen, Conversacion destino, DateTime cuando) => comunicaciones.ListaEventosConversacion.Add(
            new EventoConversacion(destino.Id, TipoEventoConversacion.ConversacionVinculada, origen.Id, cuando));
        async Task<Guid?> DestinoAsync() => (await CrearHandler(contexto, new TrabajadoresQueryContextFalso(), new AlcanceDatosServiceFalso(), comunicaciones)
            .Handle(new(centro), CancellationToken.None)).Should().ContainSingle().Subject.ConversacionOrigenId;

        Vincular(a, c, fecha.AddMinutes(10));
        Vincular(a, b, fecha);
        (await DestinoAsync()).Should().Be(b.Id);

        comunicaciones.ListaEventosConversacion.Clear();
        Vincular(a, b, fecha);
        Vincular(b, a, fecha);
        (await DestinoAsync()).Should().Be(a.Id);
    }

    [Fact]
    public async Task Solo_devuelve_las_mas_recientes_hasta_el_maximo()
    {
        var centro = Guid.NewGuid();
        var contexto = new VisitasFalsas();
        var hoy = DiaDeNegocio.Hoy();
        for (var i = 1; i <= ObtenerVisitasAnterioresDeCentroQuery.Maximo + 1; i++)
            contexto.Lista.Add(new Visita(centro, hoy.AddDays(-i), hoy.AddDays(-i), null));

        var resultado = await CrearHandler(contexto, new TrabajadoresQueryContextFalso(), new AlcanceDatosServiceFalso())
            .Handle(new(centro), CancellationToken.None);

        resultado.Should().HaveCount(ObtenerVisitasAnterioresDeCentroQuery.Maximo);
        resultado.Min(v => v.FechaInicio).Should().Be(hoy.AddDays(-ObtenerVisitasAnterioresDeCentroQuery.Maximo));
    }

    [Fact]
    public async Task El_buzon_personal_de_otro_Gestor_CAE_no_se_enlaza_ni_con_acceso_total()
    {
        var centro = Guid.NewGuid();
        var usuario = Guid.NewGuid();
        var integraciones = new IntegracionesQueryContextFalso();
        var comunicaciones = new ComunicacionesQueryContextFalso();
        var contexto = new VisitasFalsas();

        (Guid Visita, Guid Conversacion) Sembrar(string buzon, Guid? propietario)
        {
            var conexion = new ConexionIntegracion(buzon, buzon, gestorPropietarioId: propietario);
            integraciones.ConexionesLista.Add(conexion);
            var conversacion = new Conversacion("Acceso", Guid.NewGuid());
            conversacion.AsociarConexion(conexion.Id, buzon);
            comunicaciones.ListaConversaciones.Add(conversacion);
            var visita = VisitaPasadaCon(centro, conversacion);
            contexto.Lista.Add(visita);
            return (visita.Id, conversacion.Id);
        }

        var compartido = Sembrar("compartido@operador.test", null);
        var propio = Sembrar("propio@operador.test", usuario);
        var ajeno = Sembrar("ajeno@operador.test", Guid.NewGuid());

        var porVisita = (await CrearHandler(contexto, new TrabajadoresQueryContextFalso(), new AlcanceDatosServiceFalso(),
                comunicaciones, integraciones, usuario).Handle(new(centro), CancellationToken.None))
            .ToDictionary(v => v.Id, v => v.ConversacionOrigenId);

        porVisita[compartido.Visita].Should().Be(compartido.Conversacion);
        porVisita[propio.Visita].Should().Be(propio.Conversacion);
        porVisita[ajeno.Visita].Should().BeNull();
    }

    [Fact]
    public async Task Filtra_el_centro_y_separa_pasadas_y_canceladas_de_las_activas()
    {
        var centro = Guid.NewGuid();
        var hoy = DiaDeNegocio.Hoy();
        var contexto = new VisitasFalsas();
        var antigua = new Visita(centro, hoy.AddDays(-8), hoy.AddDays(-6), null);
        var reciente = new Visita(centro, hoy.AddDays(-3), hoy.AddDays(-1), null);
        reciente.MarcarDocumentacionGestionada(DateTime.UtcNow);
        var cancelada = new Visita(centro, hoy.AddDays(2), hoy.AddDays(3), null);
        cancelada.Cancelar(DateTime.UtcNow, null);
        contexto.Lista.AddRange([antigua, reciente, cancelada,
            new Visita(centro, hoy.AddDays(-1), hoy, null),
            new Visita(centro, hoy.AddDays(1), hoy.AddDays(2), null),
            new Visita(Guid.NewGuid(), hoy.AddDays(-3), hoy.AddDays(-1), null)]);
        var handler = CrearHandler(contexto, new TrabajadoresQueryContextFalso(), new AlcanceDatosServiceFalso());

        var resultado = await handler.Handle(new(centro), CancellationToken.None);

        resultado.Select(v => v.Id).Should().Equal(cancelada.Id, reciente.Id, antigua.Id);
        resultado[0].EstaCancelada.Should().BeTrue();
        resultado[1].DocumentacionGestionada.Should().BeTrue();
    }

    [Fact]
    public async Task Un_centro_no_visible_no_devuelve_visitas()
    {
        var centro = Guid.NewGuid();
        var contexto = new VisitasFalsas();
        contexto.Lista.Add(new Visita(centro, DiaDeNegocio.Hoy().AddDays(-2), DiaDeNegocio.Hoy().AddDays(-1), null));
        var handler = CrearHandler(contexto, new TrabajadoresQueryContextFalso(),
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: []));

        (await handler.Handle(new(centro), CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task Los_nombres_se_acotan_a_los_trabajadores_visibles_y_a_la_visita()
    {
        var centro = Guid.NewGuid();
        var contexto = new VisitasFalsas();
        var visita = new Visita(centro, DiaDeNegocio.Hoy().AddDays(-2), DiaDeNegocio.Hoy().AddDays(-1), null);
        contexto.Lista.Add(visita);
        var trabajadores = new TrabajadoresQueryContextFalso();
        var visible = Trabajador.DeEmpresa(Guid.NewGuid(), "Ana", "Pérez", "11111111H");
        var oculto = Trabajador.DeEmpresa(Guid.NewGuid(), "Luis", "García", "22222222J");
        trabajadores.ListaTrabajadores.AddRange([visible, oculto]);
        contexto.Participaciones.AddRange([new(visita.Id, visible.Id), new(visita.Id, oculto.Id)]);
        var handler = CrearHandler(contexto, trabajadores,
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [centro], trabajadorIdsVisibles: [visible.Id]));

        var resultado = await handler.Handle(new(centro), CancellationToken.None);

        resultado.Should().ContainSingle().Which.Trabajadores.Should().Equal("Ana Pérez");
    }
}
