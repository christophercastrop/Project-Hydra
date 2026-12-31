using CaeManager.Application.Common;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Comunicaciones;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Application.Visitas;
using CaeManager.Application.Visitas.Queries.ObtenerDetalleVisita;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Plataforma;
using CaeManager.Domain.Visitas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Visitas;

/// <summary>
/// GD-23a: Visita 360 enlaza la conversación en la que se pidió la Visita con la misma regla que las visitas anteriores de
/// Centro 360 (<see cref="ConversacionAbribleDeVisita"/>). Sin enlace, el detalle no dice si existe un hilo.
/// </summary>
public class ObtenerDetalleVisitaConversacionTests
{
    private sealed class VisitasFalsas : IVisitasQueryContext
    {
        public List<Visita> Lista { get; } = [];
        public IQueryable<Visita> Visitas => new TestAsyncQueryable<Visita>(Lista.AsQueryable());
        public IQueryable<VisitaTrabajador> VisitasTrabajadores => new TestAsyncQueryable<VisitaTrabajador>(new List<VisitaTrabajador>().AsQueryable());
    }

    private sealed class Disponibilidad(bool activo) : IDisponibilidadComunicaciones
    {
        public bool EstaActivo => activo;
    }

    private sealed class Escenario
    {
        public CentrosQueryContextFalso Centros { get; } = new();
        public EmpresasQueryContextFalso Empresas { get; } = new();
        public VisitasFalsas Visitas { get; } = new();
        public ComunicacionesQueryContextFalso Comunicaciones { get; } = new();
        public IntegracionesQueryContextFalso Integraciones { get; } = new();
        public ConfiguracionQueryContextFalso Configuracion { get; } = new();
        public Guid CentroId { get; }

        public Escenario()
        {
            var cliente = Empresa.CrearComoCliente("Cliente empresarial de ejemplo", "B10000016", false, null, null);
            var empresa = new Empresa("Empresa contratista de ejemplo");
            Empresas.ListaEmpresas.AddRange([cliente, empresa]);
            var centro = new Centro(cliente.Id, empresa.Id, "Planta Springfield");
            Centros.ListaCentros.Add(centro);
            CentroId = centro.Id;
            Configuracion.ListaParametrosSistema.Add(new ParametroSistema(umbralAmbarDias: 30, umbralRojoDias: 15));
        }

        public Visita Visita(Conversacion? origen)
        {
            var hoy = DiaDeNegocio.Hoy();
            var visita = new Visita(CentroId, hoy.AddDays(3), hoy.AddDays(4), null);
            if (origen is not null) visita.RegistrarOrigenSolicitud(origen.Id, DateTime.UtcNow);
            Visitas.Lista.Add(visita);
            return visita;
        }

        public Conversacion Hilo(Guid? clienteEmpresarialId = null)
        {
            var conversacion = new Conversacion("Solicitud de acceso", clienteEmpresarialId ?? Guid.NewGuid());
            Comunicaciones.ListaConversaciones.Add(conversacion);
            return conversacion;
        }

        public void Vincular(Conversacion origen, Conversacion destino, DateTime cuando) => Comunicaciones.ListaEventosConversacion.Add(
            new EventoConversacion(destino.Id, TipoEventoConversacion.ConversacionVinculada, origen.Id, cuando));

        public async Task<Guid?> ConversacionAsync(Visita visita, IAlcanceDatosService? alcance = null, string? rol = "GestorCae",
            bool moduloActivo = true, IPoliticaNotaInterna? politica = null, Guid? usuario = null) =>
            (await DetalleAsync(visita, alcance, rol, moduloActivo, politica, usuario)).ConversacionOrigenId;

        public async Task<DetalleVisitaDto> DetalleAsync(Visita visita, IAlcanceDatosService? alcance, string? rol,
            bool moduloActivo = true, IPoliticaNotaInterna? politica = null, Guid? usuario = null)
        {
            var detalle = await new ObtenerDetalleVisitaQueryHandler(Centros, Empresas, new TrabajadoresQueryContextFalso(), Visitas,
                    alcance ?? new AlcanceDatosServiceFalso(), Configuracion, politica ?? PoliticaNotaInternaPruebas.Con(rol),
                    Comunicaciones, Integraciones, new CurrentUserServiceFalso(usuario ?? Guid.NewGuid(), rol),
                    new TenantActualFijo(Guid.NewGuid()), new Disponibilidad(moduloActivo))
                .Handle(new ObtenerDetalleVisitaQuery(visita.Id), CancellationToken.None);
            detalle.Should().NotBeNull("no poder abrir el hilo no oculta la Visita");
            return detalle!;
        }
    }

    [Fact]
    public async Task Sin_version_de_la_Visita_no_se_ofrece_reabrir_aunque_el_Centro_este_en_cartera()
    {
        var escenario = new Escenario();
        var visita = escenario.Visita(escenario.Hilo());
        Sellar(visita);
        typeof(EntidadBase).GetProperty(nameof(EntidadBase.Version))!.SetValue(visita, Guid.Empty);
        var cartera = new AlcanceDatosServiceFalso(centroIdsParaGestion: [visita.CentroId]);

        var detalle = await escenario.DetalleAsync(visita, cartera, "GestorCae");

        detalle.PuedeReabrirExpediente.Should().BeFalse();
    }

    [Theory]
    [InlineData("GestorCae", true, true)]
    [InlineData("GestorCae", false, false)]
    [InlineData("GestorCae", null, false)]
    [InlineData("CoordinadorCae", true, false)]
    [InlineData("Consulta", true, false)]
    [InlineData(null, true, false)]
    public async Task Reapertura_exige_rol_efectivo_y_cartera_de_gestion_sobre_el_Centro(
        string? rol, bool? enCartera, bool ofrecer)
    {
        var escenario = new Escenario();
        var visita = escenario.Visita(escenario.Hilo());
        Sellar(visita);
        // La lectura siempre está permitida. null en gestión equivale a acceso sin restricción.
        var alcance = new AlcanceDatosServiceFalso(centroIdsParaGestion: enCartera switch
        {
            true => [visita.CentroId],
            false => [],
            null => null
        });

        var detalle = await escenario.DetalleAsync(visita, alcance, rol);

        detalle.PuedeReabrirExpediente.Should().Be(ofrecer);
    }

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(1, true, true)]
    [InlineData(0, true, false)]
    [InlineData(-1, true, false)]
    public async Task Reapertura_se_oculta_sin_sello_cancelada_o_desde_el_dia_de_inicio(
        int dias, bool sellada, bool cancelada)
    {
        var escenario = new Escenario();
        var fecha = DiaDeNegocio.Hoy().AddDays(dias);
        var visita = new Visita(escenario.CentroId, fecha, fecha, null);
        escenario.Visitas.Lista.Add(visita);
        visita.RegistrarOrigenSolicitud(Guid.NewGuid(), DateTime.UtcNow.AddDays(-3));
        if (sellada) Sellar(visita);
        if (cancelada) visita.Cancelar(DateTime.UtcNow, "Aplazada");
        var alcance = new AlcanceDatosServiceFalso(centroIdsParaGestion: [visita.CentroId]);

        var detalle = await escenario.DetalleAsync(visita, alcance, "GestorCae");

        detalle.PuedeReabrirExpediente.Should().BeFalse();
    }

    private static void Sellar(Visita visita) =>
        visita.MarcarExpedienteCompleto(DateTime.UtcNow,
            new ResultadoAntelacion(30m, 24m, 6m, TramoAntelacion.Urgente, AtribucionUrgencia.SolicitudTardiaCliente))
            .Should().BeTrue();

    /// <summary>Con acceso a todo, para que lo único que decida sea si entra en la bandeja.</summary>
    [Theory]
    [InlineData("GestorCae", true, true)]
    [InlineData("Consulta", true, true)]
    [InlineData("Cliente", true, false)]
    [InlineData(null, true, false)]
    [InlineData("GestorCae", false, false)]
    public async Task La_conversacion_solo_viaja_a_quien_entra_en_la_bandeja_con_el_modulo_abierto(string? rol, bool moduloActivo, bool viaja)
    {
        var escenario = new Escenario();
        var hilo = escenario.Hilo();
        var visita = escenario.Visita(hilo);

        (await escenario.ConversacionAsync(visita, rol: rol, moduloActivo: moduloActivo)).Should().Be(viaja ? hilo.Id : null);
    }

    [Fact]
    public async Task Una_Visita_creada_a_mano_no_trae_conversacion()
    {
        var escenario = new Escenario();
        escenario.Hilo();

        (await escenario.ConversacionAsync(escenario.Visita(null))).Should().BeNull();
    }

    /// <summary>La política deja leer a Soporte TALVEG, pero la bandeja no: sin rol de negocio el enlace no abriría nada.</summary>
    [Fact]
    public async Task Una_Sesion_Privilegiada_sin_rol_de_negocio_no_recibe_el_enlace()
    {
        var escenario = new Escenario();
        var visita = escenario.Visita(escenario.Hilo());
        var politica = PoliticaNotaInternaPruebas.Con(null, PoliticaNotaInternaPruebas.Sesion(CapacidadPrivilegio.SoporteLectura));
        (await politica.PuedeLeerAsync()).Should().BeTrue("control: lo que cierra aquí es el rol");

        (await escenario.ConversacionAsync(visita, rol: null, politica: politica)).Should().BeNull();
    }

    [Fact]
    public async Task En_una_impersonacion_no_viaja_aunque_el_rol_entre_en_la_bandeja()
    {
        var escenario = new Escenario();
        var visita = escenario.Visita(escenario.Hilo());
        var politica = PoliticaNotaInternaPruebas.Con("GestorCae", PoliticaNotaInternaPruebas.Sesion(CapacidadPrivilegio.Impersonacion));

        (await escenario.ConversacionAsync(visita, politica: politica)).Should().BeNull();
    }

    [Fact]
    public async Task Solo_viaja_si_quien_consulta_puede_ver_esa_conversacion()
    {
        var escenario = new Escenario();
        var enCartera = Guid.NewGuid();
        var visible = escenario.Visita(escenario.Hilo(enCartera));
        var ajena = escenario.Visita(escenario.Hilo());
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [enCartera],
            centroIdsVisibles: [escenario.CentroId], centroIdsParaGestion: [escenario.CentroId]);

        (await escenario.ConversacionAsync(visible, alcance)).Should().NotBeNull();
        (await escenario.ConversacionAsync(ajena, alcance)).Should().BeNull("el Cliente empresarial del hilo está fuera de la cartera");
    }

    [Fact]
    public async Task El_buzon_personal_de_otro_Gestor_CAE_no_se_enlaza_ni_con_acceso_total()
    {
        var escenario = new Escenario();
        var usuario = Guid.NewGuid();

        Visita Sembrar(string buzon, Guid? propietario)
        {
            var conexion = new ConexionIntegracion(buzon, buzon, gestorPropietarioId: propietario);
            escenario.Integraciones.ConexionesLista.Add(conexion);
            var hilo = escenario.Hilo();
            hilo.AsociarConexion(conexion.Id, buzon);
            return escenario.Visita(hilo);
        }

        var propio = Sembrar("propio@operador.test", usuario);
        var ajeno = Sembrar("ajeno@operador.test", Guid.NewGuid());

        (await escenario.ConversacionAsync(propio, usuario: usuario)).Should().NotBeNull();
        (await escenario.ConversacionAsync(ajeno, usuario: usuario)).Should().BeNull();
    }

    /// <summary>A se vinculó antes de la Visita (se llevó otros mensajes), y después a B; B se vinculó a C.</summary>
    [Fact]
    public async Task Sigue_los_vinculos_posteriores_a_la_Visita_hasta_el_hilo_que_tiene_hoy_los_mensajes()
    {
        var escenario = new Escenario();
        var (a, anterior, b, c) = (escenario.Hilo(), escenario.Hilo(), escenario.Hilo(), escenario.Hilo());
        var visita = escenario.Visita(a);
        var ahora = DateTime.UtcNow;

        escenario.Vincular(a, anterior, ahora.AddMinutes(-60));
        (await escenario.ConversacionAsync(visita)).Should().Be(a.Id, "los mensajes de la Visita llegaron después de ese vínculo");

        escenario.Vincular(b, c, ahora.AddMinutes(20));
        escenario.Vincular(a, b, ahora.AddMinutes(10));
        (await escenario.ConversacionAsync(visita)).Should().Be(c.Id);
    }

    [Fact]
    public async Task Con_dos_destinos_a_la_vez_o_con_el_destino_eliminado_no_enlaza_ningun_hilo()
    {
        var escenario = new Escenario();
        var (a, b, c) = (escenario.Hilo(), escenario.Hilo(), escenario.Hilo());
        var visita = escenario.Visita(a);
        var fecha = DateTime.UtcNow.AddMinutes(10);

        escenario.Vincular(a, b, fecha);
        escenario.Vincular(a, c, fecha);
        (await escenario.ConversacionAsync(visita)).Should().BeNull("no se sabe cuál de los dos se llevó los mensajes");

        escenario.Comunicaciones.ListaEventosConversacion.Clear();
        escenario.Vincular(a, b, fecha);
        escenario.Comunicaciones.ListaConversaciones.Remove(b);
        (await escenario.ConversacionAsync(visita)).Should().BeNull("ni el eliminado ni el de origen, que ya no tiene los mensajes");

    }

    /// <summary>Cifras fijas, no la constante: subir el tope sin decidirlo tiene que romper esta prueba.</summary>
    [Theory]
    [InlineData(4, true)]
    [InlineData(5, false)]
    [InlineData(6, false)]
    public async Task Al_llegar_a_cinco_vinculos_seguidos_no_enlaza_ningun_hilo(int vinculos, bool enlaza)
    {
        var escenario = new Escenario();
        var hilos = Enumerable.Range(0, vinculos + 1).Select(_ => escenario.Hilo()).ToList();
        var visita = escenario.Visita(hilos[0]);
        for (var i = 0; i < vinculos; i++)
            escenario.Vincular(hilos[i], hilos[i + 1], DateTime.UtcNow.AddMinutes(i + 1));

        (await escenario.ConversacionAsync(visita)).Should().Be(enlaza ? hilos[^1].Id : null);
    }

    /// <summary>A se vinculó a B, se reabrió y se vinculó a C; se registran en orden inverso: decide la fecha, no el orden.</summary>
    [Fact]
    public async Task De_dos_vinculos_posteriores_cuenta_el_primero_por_fecha()
    {
        var escenario = new Escenario();
        var (a, b, c) = (escenario.Hilo(), escenario.Hilo(), escenario.Hilo());
        var visita = escenario.Visita(a);
        var fecha = DateTime.UtcNow.AddMinutes(10);

        escenario.Vincular(a, c, fecha.AddMinutes(10));
        escenario.Vincular(a, b, fecha);

        (await escenario.ConversacionAsync(visita)).Should().Be(b.Id);
    }

    [Fact]
    public async Task Si_el_hilo_se_vinculo_a_otro_decide_la_visibilidad_del_destino()
    {
        var escenario = new Escenario();
        var enCartera = Guid.NewGuid();
        var origen = escenario.Hilo(enCartera);
        var destinoAjeno = escenario.Hilo();
        var visita = escenario.Visita(origen);
        escenario.Vincular(origen, destinoAjeno, DateTime.UtcNow.AddMinutes(1));
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [enCartera],
            centroIdsVisibles: [escenario.CentroId], centroIdsParaGestion: [escenario.CentroId]);

        (await escenario.ConversacionAsync(visita, alcance)).Should().BeNull(
            "el origen es visible, pero sus mensajes están en un hilo fuera de la cartera");
    }

    [Fact]
    public async Task Un_hilo_cuya_conexion_ya_no_existe_no_se_enlaza()
    {
        var escenario = new Escenario();
        var hilo = Conversacion.CrearWhatsApp("+34600000000", Guid.NewGuid(), Guid.NewGuid(), null);
        escenario.Comunicaciones.ListaConversaciones.Add(hilo);

        (await escenario.ConversacionAsync(escenario.Visita(hilo))).Should().BeNull("la conexión por la que entró no existe");
    }
}
