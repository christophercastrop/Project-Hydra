using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionesDeCentro;
using CaeManager.Application.Gestiones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Visitas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Gestiones;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Visitas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>
/// Pestaña «Conversaciones» de Centro 360: quién tiene la lectura (si no, <c>null</c> y no hay pestaña) y qué hilos salen. Los
/// cinco vínculos Conversación-Centro se prueban uno a uno con la búsqueda de la bandeja, que usa la misma consulta.
/// </summary>
public class ObtenerConversacionesDeCentroQueryTests
{
    private readonly ComunicacionesQueryContextFalso _comunicaciones = new();
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly IntegracionesQueryContextFalso _integraciones = new();
    private readonly List<Visita> _visitas = [];
    private readonly Guid _enCartera = Guid.NewGuid();

    private Centro UnCentro(string nombre)
    {
        var centro = new Centro(Guid.NewGuid(), Guid.NewGuid(), nombre);
        _centros.ListaCentros.Add(centro);
        return centro;
    }

    private Conversacion HiloEnElCentro(Centro centro, string asunto, Guid cliente, DateTime ultimoMensajeUtc)
    {
        var conversacion = new Conversacion(asunto, cliente);
        _comunicaciones.ListaConversaciones.Add(conversacion);
        _comunicaciones.ListaMensajes.Add(conversacion.AgregarMensaje(
            DireccionMensaje.Entrante, CanalConversacion.Correo, "contacto@ejemplo.test", "<p>Hola</p>", ultimoMensajeUtc));
        conversacion.AlinearFechaConLosMensajes();
        var visita = new Visita(centro.Id, new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 2), null);
        _visitas.Add(visita);
        _comunicaciones.ListaEventosConversacion.Add(
            new EventoConversacion(conversacion.Id, TipoEventoConversacion.VisitaCreada, visita.Id, ultimoMensajeUtc));
        return conversacion;
    }

    private ObtenerConversacionesDeCentroQueryHandler Handler(
        Guid[] centrosVisibles, string? rol = "GestorCae", bool moduloActivo = true, IPoliticaNotaInterna? politica = null) =>
        new(_comunicaciones, _integraciones, _centros, new GestionesVacias(), new VisitasFijas(_visitas),
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_enCartera], centroIdsVisibles: centrosVisibles),
            new CurrentUserServiceFalso(Guid.NewGuid(), rol), new TenantActualFijo(Guid.NewGuid()), new Disponibilidad(moduloActivo),
            politica ?? PoliticaNotaInternaPruebas.Con(rol));

    [Theory]
    [InlineData("GestorCae", true, true)]
    [InlineData("Consulta", true, true)]
    [InlineData("Cliente", true, false)]
    [InlineData(null, true, false)]
    [InlineData("GestorCae", false, false)]
    public async Task La_lectura_solo_la_tiene_quien_entra_en_la_bandeja(string? rol, bool moduloActivo, bool laTiene)
    {
        var centro = UnCentro("Planta norte");
        HiloEnElCentro(centro, "Acceso", _enCartera, new DateTime(2026, 11, 20, 9, 0, 0, DateTimeKind.Utc));

        var resultado = await Handler([centro.Id], rol, moduloActivo).Handle(new(centro.Id), CancellationToken.None);

        if (laTiene) resultado.Should().ContainSingle();
        else resultado.Should().BeNull("sin la lectura no hay pestaña, y null no es una lista vacía");
    }

    [Fact]
    public async Task Un_Centro_fuera_de_la_cartera_no_da_la_lectura()
    {
        var centro = UnCentro("Planta norte");
        HiloEnElCentro(centro, "Acceso", _enCartera, new DateTime(2026, 11, 20, 9, 0, 0, DateTimeKind.Utc));

        (await Handler([Guid.NewGuid()]).Handle(new(centro.Id), CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Salen_solo_los_hilos_de_ese_Centro_que_quien_consulta_puede_abrir_del_mas_reciente_al_mas_antiguo()
    {
        var centro = UnCentro("Planta norte");
        var otro = UnCentro("Planta sur");
        var antiguo = HiloEnElCentro(centro, "Antiguo", _enCartera, new DateTime(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc));
        var reciente = HiloEnElCentro(centro, "Reciente", _enCartera, new DateTime(2026, 11, 20, 9, 0, 0, DateTimeKind.Utc));
        HiloEnElCentro(centro, "De otra cartera", Guid.NewGuid(), new DateTime(2026, 11, 21, 9, 0, 0, DateTimeKind.Utc));
        HiloEnElCentro(otro, "De otro Centro", _enCartera, new DateTime(2026, 11, 22, 9, 0, 0, DateTimeKind.Utc));

        var resultado = await Handler([centro.Id, otro.Id]).Handle(new(centro.Id), CancellationToken.None);

        resultado!.Select(c => c.Id).Should().Equal(reciente.Id, antiguo.Id);
    }

    [Fact]
    public async Task Sin_hilos_la_lista_viene_vacia_y_no_nula()
    {
        var centro = UnCentro("Planta norte");

        (await Handler([centro.Id]).Handle(new(centro.Id), CancellationToken.None)).Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public async Task Un_Centro_que_no_existe_en_el_ambito_no_da_la_lectura_aunque_el_alcance_lo_admita()
    {
        var idDeFuera = Guid.NewGuid();

        (await Handler([idDeFuera]).Handle(new(idDeFuera), CancellationToken.None)).Should().BeNull();
    }

    /// <summary>La puerta de rol no descansa en la nota interna: una Sesión Privilegiada la ve sin tener rol de negocio.</summary>
    [Theory]
    [InlineData("Cliente")]
    [InlineData(null)]
    public async Task Sin_rol_de_la_bandeja_no_hay_lectura_aunque_la_nota_interna_si_se_lea(string? rol)
    {
        var centro = UnCentro("Planta norte");

        (await Handler([centro.Id], rol, politica: PoliticaNotaInternaPruebas.Con("Administrador"))
            .Handle(new(centro.Id), CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Sin_permiso_de_nota_interna_no_hay_lectura()
    {
        var centro = UnCentro("Planta norte");
        HiloEnElCentro(centro, "Acceso", _enCartera, new DateTime(2026, 11, 20, 9, 0, 0, DateTimeKind.Utc));

        (await Handler([centro.Id], politica: new SinNotaInterna()).Handle(new(centro.Id), CancellationToken.None))
            .Should().BeNull();
    }

    [Fact]
    public async Task El_hilo_de_un_buzon_personal_ajeno_o_de_una_conexion_que_ya_no_existe_no_sale()
    {
        var centro = UnCentro("Planta norte");
        var compartido = new ConexionIntegracion("cae@ejemplo.test", "Buzón compartido");
        var personalAjeno = new ConexionIntegracion("otra@ejemplo.test", "Buzón personal", gestorPropietarioId: Guid.NewGuid());
        _integraciones.ConexionesLista.AddRange([compartido, personalAjeno]);
        var fecha = new DateTime(2026, 11, 20, 9, 0, 0, DateTimeKind.Utc);
        var visible = HiloEnElCentro(centro, "Del compartido", _enCartera, fecha);
        visible.AsociarConexion(compartido.Id, "hilo-1");
        HiloEnElCentro(centro, "Del personal ajeno", _enCartera, fecha).AsociarConexion(personalAjeno.Id, "hilo-2");
        HiloEnElCentro(centro, "De una conexión eliminada", _enCartera, fecha).AsociarConexion(Guid.NewGuid(), "hilo-3");

        var resultado = await Handler([centro.Id]).Handle(new(centro.Id), CancellationToken.None);

        resultado!.Select(c => c.Id).Should().Equal(visible.Id);
    }

    [Fact]
    public async Task Como_mucho_salen_las_mas_recientes_hasta_el_maximo()
    {
        var centro = UnCentro("Planta norte");
        var inicio = new DateTime(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc);
        var masAntiguo = HiloEnElCentro(centro, "El más antiguo", _enCartera, inicio);
        for (var i = 1; i <= ObtenerConversacionesDeCentroQuery.Maximo; i++)
            HiloEnElCentro(centro, $"Hilo {i}", _enCartera, inicio.AddHours(i));

        var resultado = await Handler([centro.Id]).Handle(new(centro.Id), CancellationToken.None);

        resultado.Should().HaveCount(ObtenerConversacionesDeCentroQuery.Maximo);
        resultado!.Select(c => c.Id).Should().NotContain(masAntiguo.Id);
    }

    private sealed class SinNotaInterna : IPoliticaNotaInterna
    {
        public Task<bool> PuedeLeerAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> TieneAccesoTotalAlTenantAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class Disponibilidad(bool activo) : IDisponibilidadComunicaciones
    {
        public bool EstaActivo => activo;
    }

    private sealed class VisitasFijas(List<Visita> visitas) : IVisitasQueryContext
    {
        public IQueryable<Visita> Visitas => new TestAsyncQueryable<Visita>(visitas.AsQueryable());
        public IQueryable<VisitaTrabajador> VisitasTrabajadores => throw new NotSupportedException();
    }

    private sealed class GestionesVacias : IGestionesQueryContext
    {
        public IQueryable<Gestion> Gestiones => new TestAsyncQueryable<Gestion>(new List<Gestion>().AsQueryable());
        public IQueryable<GestionAutomatica> GestionesAutomaticas => throw new NotSupportedException();
        public IQueryable<PasoGestionAutomatica> PasosGestionAutomatica => throw new NotSupportedException();
    }
}
