using CaeManager.Application.Common;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Proyectos.Commands.CerrarProyecto;
using CaeManager.Application.Proyectos.Commands.ReabrirProyecto;
using CaeManager.Application.Tests.Asignaciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Trabajadores;
using CaeManager.Application.Trabajadores.Commands.EliminarTrabajador;
using CaeManager.Domain.Common;
using CaeManager.Domain.Proyectos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Proyectos;

/// <summary>
/// Cerrar a mano una obra o un evento da de baja a sus técnicos activos con la fecha de cierre (decisión del 2026-12-25), y
/// reabrirlo deshace exactamente esas bajas.
/// </summary>
public class CierreDeProyectoYTecnicosTests
{
    private static readonly DateOnly Hoy = DiaDeNegocio.Hoy();
    private static readonly DateOnly Inicio = Hoy.AddDays(-60);

    private readonly ProyectoRepositorioFalso _proyectos = new();
    private readonly ProyectoTecnicoRepositorioFalso _tecnicos = new();
    private readonly UnitOfWorkFalso _guardado = new();

    private Proyecto Crear(TipoProyecto tipo = TipoProyecto.Obra, DateOnly? fin = null)
    {
        var proyecto = Proyecto.Crear(Guid.NewGuid(), Guid.NewGuid(), $"Proyecto {Guid.NewGuid()}", Inicio, fin ?? Hoy.AddDays(30), null, tipo);
        _proyectos.Agregar(proyecto);
        return proyecto;
    }

    private ProyectoTecnico Asignar(Proyecto proyecto, DateOnly alta, Guid? trabajador = null)
    {
        var tecnico = new ProyectoTecnico(proyecto.Id, trabajador ?? Guid.NewGuid(), alta);
        _tecnicos.Agregar(tecnico);
        return tecnico;
    }

    private Task<Result> CerrarAsync(Proyecto proyecto, DateOnly fecha, IAlcanceDatosService? alcance = null, Guid version = default) =>
        new CerrarProyectoCommandHandler(_proyectos, _tecnicos, alcance ?? new AlcanceDatosServiceFalso(tieneAccesoTotal: true), _guardado)
            .Handle(new CerrarProyectoCommand(proyecto.Id, fecha, version), CancellationToken.None);

    private Task<Result> ReabrirAsync(Proyecto proyecto, DateOnly? nuevoFin = null) =>
        new ReabrirProyectoCommandHandler(_proyectos, _tecnicos, new AlcanceDatosServiceFalso(tieneAccesoTotal: true), _guardado,
            new TransaccionDeComandoFalsa(), new CandadoTrabajadorFalso())
            .Handle(new ReabrirProyectoCommand(proyecto.Id, NuevaFechaFinPrevista: nuevoFin), CancellationToken.None);

    [Theory]
    [InlineData(TipoProyecto.Obra, 0)]
    [InlineData(TipoProyecto.Obra, -20)]
    [InlineData(TipoProyecto.Obra, 15)]
    [InlineData(TipoProyecto.Evento, -5)]
    public async Task Cerrar_da_de_baja_a_los_tecnicos_activos_con_la_fecha_de_cierre(TipoProyecto tipo, int dias)
    {
        var proyecto = Crear(tipo);
        var uno = Asignar(proyecto, Inicio);
        var otro = Asignar(proyecto, Inicio.AddDays(3));

        (await CerrarAsync(proyecto, Hoy.AddDays(dias))).EsExitoso.Should().BeTrue();

        proyecto.FechaCierreReal.Should().Be(Hoy.AddDays(dias));
        foreach (var tecnico in new[] { uno, otro })
        {
            tecnico.FechaBaja.Should().Be(Hoy.AddDays(dias));
            tecnico.MotivoBaja.Should().Be(MotivoBajaProyectoTecnico.CierreDelProyecto);
        }
        _guardado.VecesGuardado.Should().Be(1, "el cierre y las bajas van en un solo guardado");
    }

    [Fact]
    public async Task Cerrar_no_toca_las_bajas_previas_ni_otros_Proyectos_y_respeta_un_alta_posterior()
    {
        var proyecto = Crear();
        var otroProyecto = Crear();
        var trabajador = Guid.NewGuid();
        var deBajaAntes = Asignar(proyecto, Inicio);
        deBajaAntes.DarDeBaja(Inicio.AddDays(2));
        var tardio = Asignar(proyecto, Hoy.AddDays(-1), trabajador);
        var enOtroProyecto = Asignar(otroProyecto, Inicio, trabajador);

        (await CerrarAsync(proyecto, Hoy.AddDays(-10))).EsExitoso.Should().BeTrue();

        deBajaAntes.FechaBaja.Should().Be(Inicio.AddDays(2));
        deBajaAntes.MotivoBaja.Should().Be(MotivoBajaProyectoTecnico.Desasignado);
        tardio.FechaBaja.Should().Be(Hoy.AddDays(-1), "una baja no puede ser anterior al alta");
        enOtroProyecto.EstaActivo.Should().BeTrue("el mismo Trabajador sigue en su otro Proyecto");
    }

    [Theory]
    [InlineData("fuera de cartera")]
    [InlineData("version")]
    [InlineData("fecha")]
    public async Task Un_cierre_rechazado_no_da_de_baja_a_nadie(string causa)
    {
        var proyecto = Crear();
        var tecnico = Asignar(proyecto, Inicio);

        var resultado = causa switch
        {
            "fuera de cartera" => await CerrarAsync(proyecto, Hoy, new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [])),
            "version" => await CerrarAsync(proyecto, Hoy, version: Guid.NewGuid()),
            _ => await CerrarAsync(proyecto, Inicio.AddDays(-1))
        };

        resultado.EsFallido.Should().BeTrue();
        tecnico.EstaActivo.Should().BeTrue();
        _guardado.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Reabrir_reactiva_solo_a_quien_dio_de_baja_el_cierre_y_permite_corregir_la_fecha()
    {
        var proyecto = Crear();
        var activo = Asignar(proyecto, Inicio);
        var deBajaAntes = Asignar(proyecto, Inicio);
        deBajaAntes.DarDeBaja(Inicio.AddDays(2));
        await CerrarAsync(proyecto, Hoy.AddDays(-30));

        (await ReabrirAsync(proyecto)).EsExitoso.Should().BeTrue();

        activo.EstaActivo.Should().BeTrue();
        activo.FechaAlta.Should().Be(Inicio);
        activo.MotivoBaja.Should().BeNull();
        deBajaAntes.FechaBaja.Should().Be(Inicio.AddDays(2), "su baja no la hizo el cierre");

        (await CerrarAsync(proyecto, Hoy)).EsExitoso.Should().BeTrue();
        activo.FechaBaja.Should().Be(Hoy, "cerrar de nuevo con la fecha correcta corrige también la baja");
    }

    [Fact]
    public async Task Reabrir_conserva_la_baja_de_hoy_si_se_elimino_al_Trabajador_tras_un_cierre_futuro()
    {
        var proyecto = Crear();
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Ana", "Prueba", "12345678Z");
        var trabajadores = new TrabajadorRepositorioFalso();
        trabajadores.Agregar(trabajador);
        var tecnico = Asignar(proyecto, Inicio, trabajador.Id);
        var cierre = Hoy.AddDays(10);
        (await CerrarAsync(proyecto, cierre)).EsExitoso.Should().BeTrue();
        proyecto.FechaCierreReal.Should().Be(cierre);
        tecnico.FechaBaja.Should().Be(cierre);
        tecnico.MotivoBaja.Should().Be(MotivoBajaProyectoTecnico.CierreDelProyecto);

        var eliminar = new EliminarTrabajadorCommandHandler(
            trabajadores, new AsignacionRepositorioFalso(), new BajaDeTecnicosDeTrabajador(_tecnicos),
            new AlcanceDatosServiceFalso(tieneAccesoTotal: true), _guardado, new CurrentUserServiceFalso(Guid.NewGuid()),
            new TransaccionDeComandoFalsa(), new CandadoTrabajadorFalso());
        (await eliminar.Handle(new EliminarTrabajadorCommand(trabajador.Id), CancellationToken.None)).EsExitoso.Should().BeTrue();
        trabajador.EstaEliminado.Should().BeTrue();
        _tecnicos.TrabajadoresEliminados.Add(trabajador.Id);
        tecnico.FechaBaja.Should().Be(Hoy);
        tecnico.MotivoBaja.Should().Be(MotivoBajaProyectoTecnico.Desasignado);

        (await ReabrirAsync(proyecto)).EsExitoso.Should().BeTrue();

        tecnico.FechaBaja.Should().Be(Hoy);
        tecnico.MotivoBaja.Should().Be(MotivoBajaProyectoTecnico.Desasignado);
    }

    [Fact]
    public async Task Quien_no_vuelve_al_reabrir_queda_de_baja_desde_el_dia_siguiente_al_cierre()
    {
        var proyecto = Crear();
        var tecnico = Asignar(proyecto, Inicio);
        await CerrarAsync(proyecto, Hoy.AddDays(10));
        _tecnicos.TrabajadoresEliminados.Add(tecnico.TrabajadorId);

        (await ReabrirAsync(proyecto)).EsExitoso.Should().BeTrue();

        tecnico.FechaBaja.Should().Be(Hoy.AddDays(11));
        tecnico.MotivoBaja.Should().Be(MotivoBajaProyectoTecnico.Desasignado);
    }

    [Fact]
    public async Task Quien_no_vuelve_al_reabrir_conserva_su_baja_y_una_reapertura_posterior_no_lo_recupera()
    {
        var proyecto = Crear();
        var trabajador = Guid.NewGuid();
        var primera = Asignar(proyecto, Inicio, trabajador);
        var cierre = Hoy.AddDays(-10);
        var bajaEsperada = cierre < new DateOnly(2026, 12, 31) ? cierre : cierre.AddDays(1);
        (await CerrarAsync(proyecto, cierre)).EsExitoso.Should().BeTrue();
        _tecnicos.TrabajadoresEliminados.Add(trabajador);
        (await ReabrirAsync(proyecto)).EsExitoso.Should().BeTrue();

        primera.FechaBaja.Should().Be(bajaEsperada);
        primera.MotivoBaja.Should().Be(MotivoBajaProyectoTecnico.Desasignado);

        _tecnicos.TrabajadoresEliminados.Clear();
        var segunda = Asignar(proyecto, Hoy.AddDays(-5), trabajador);
        await CerrarAsync(proyecto, Hoy);
        (await ReabrirAsync(proyecto)).EsExitoso.Should().BeTrue();

        segunda.EstaActivo.Should().BeTrue();
        primera.FechaBaja.Should().Be(bajaEsperada, "su baja es de un cierre anterior, ya deshecho");
    }

    [Fact]
    public async Task Reabrir_un_evento_cerrado_por_el_Sistema_no_reactiva_a_sus_participantes()
    {
        var evento = Crear(TipoProyecto.Evento, Hoy.AddDays(-1));
        var participante = Asignar(evento, Inicio);
        evento.CerrarEventoTerminado(Hoy).Should().BeTrue();
        participante.DarDeBajaPorCierre(Hoy.AddDays(-1), MotivoBajaProyectoTecnico.FinDelEvento);

        (await ReabrirAsync(evento, Hoy.AddDays(5))).EsExitoso.Should().BeTrue();

        participante.FechaBaja.Should().Be(Hoy.AddDays(-1));
    }
}
