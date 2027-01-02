using CaeManager.Application.Asignaciones;
using CaeManager.Application.Centros.Commands.EliminarCentro;
using CaeManager.Application.Centros.Commands.EliminarCentros;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Tests.Centros;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Tests.Trabajadores;
using CaeManager.Application.Trabajadores.Commands.EliminarTrabajador;
using CaeManager.Application.Trabajadores.Commands.EliminarTrabajadores;
using CaeManager.Application.Trabajadores.Commands.ResolverDeteccionAusente;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Proyectos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Asignaciones;

/// <summary>
/// <b>Ninguna de las cinco rutas de borrado deja una asignación activa
/// colgando de un extremo muerto.</b>
///
/// <para>
/// El caso mínimo que motivó esto son tres clics —crear centro, asignar
/// trabajador, borrar centro— y no lo veía nadie porque el filtro global
/// esconde el centro borrado: la asignación seguía con
/// <c>FechaBaja IS NULL</c> y el sistema no podía observar la violación.
/// Hay un test <b>por ruta</b> a propósito: son cinco caminos distintos y un
/// solo test sobre uno de ellos habría dejado los otros cuatro sin cubrir,
/// que es exactamente como el inventario de F5 se quedó en cuatro rutas
/// cuando eran cinco.
/// </para>
/// </summary>
public class CierreDeAsignacionesEnBorradoTests
{
    private static readonly DateOnly Alta = new(2026, 1, 15);

    private static Centro CrearCentro() => new(Guid.NewGuid(), Guid.NewGuid(), "Planta de Getafe");

    private static Trabajador CrearTrabajador(string dni = "12345678Z") => Trabajador.DeEmpresa(
        Guid.NewGuid(), "Manuel", "Moreno Domínguez", dni, new DateOnly(1985, 4, 12), null, null, null);

    private static Asignacion Asignar(AsignacionRepositorioFalso repositorio, Guid trabajadorId, Guid centroId)
    {
        var asignacion = new Asignacion(trabajadorId, centroId, Alta);
        repositorio.Agregar(asignacion);
        return asignacion;
    }

    private static ProyectoTecnico Tecnico(ProyectoTecnicoRepositorioFalso repositorio, Guid trabajadorId, DateOnly? alta = null)
    {
        var tecnico = new ProyectoTecnico(Guid.NewGuid(), trabajadorId, alta ?? Alta);
        repositorio.Agregar(tecnico);
        return tecnico;
    }

    // ---------- Centro ----------

    [Fact]
    public async Task Eliminar_un_centro_cierra_sus_asignaciones_activas()
    {
        var centro = CrearCentro();
        var centros = new CentroRepositorioFalso();
        centros.Agregar(centro);
        var asignaciones = new AsignacionRepositorioFalso();
        var asignacion = Asignar(asignaciones, Guid.NewGuid(), centro.Id);
        var unitOfWork = new UnitOfWorkFalso();
        var handler = new EliminarCentroCommandHandler(
            centros, asignaciones, new AlcanceDatosServiceFalso(), unitOfWork, new CurrentUserServiceFalso(Guid.NewGuid()),
            new CaeManager.Application.Tests.Documentos.SerializacionAltasAcreditacionEmpresaFalsa(), new CaeManager.Application.Common.InvalidadorAlcanceInerte());

        var resultado = await handler.Handle(new EliminarCentroCommand(centro.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        centro.EstaEliminado.Should().BeTrue();
        asignacion.EstaActiva.Should().BeFalse("una asignación no sobrevive al centro que la sostiene");
    }

    [Fact]
    public async Task Eliminar_un_centro_no_toca_las_asignaciones_de_otro_centro()
    {
        var centro = CrearCentro();
        var otroCentro = CrearCentro();
        var centros = new CentroRepositorioFalso();
        centros.Agregar(centro);
        centros.Agregar(otroCentro);
        var asignaciones = new AsignacionRepositorioFalso();
        var ajena = Asignar(asignaciones, Guid.NewGuid(), otroCentro.Id);
        var unitOfWork = new UnitOfWorkFalso();
        var handler = new EliminarCentroCommandHandler(
            centros, asignaciones, new AlcanceDatosServiceFalso(), unitOfWork, new CurrentUserServiceFalso(Guid.NewGuid()),
            new CaeManager.Application.Tests.Documentos.SerializacionAltasAcreditacionEmpresaFalsa(), new CaeManager.Application.Common.InvalidadorAlcanceInerte());

        await handler.Handle(new EliminarCentroCommand(centro.Id), CancellationToken.None);

        ajena.EstaActiva.Should().BeTrue();
    }

    [Fact]
    public async Task Eliminar_un_centro_fuera_de_cartera_no_cierra_nada()
    {
        // El cierre va DESPUÉS del guard de alcance: si el borrado no ocurre,
        // la asignación tampoco puede cerrarse.
        var centro = CrearCentro();
        var centros = new CentroRepositorioFalso();
        centros.Agregar(centro);
        var asignaciones = new AsignacionRepositorioFalso();
        var asignacion = Asignar(asignaciones, Guid.NewGuid(), centro.Id);
        var unitOfWork = new UnitOfWorkFalso();
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: []);
        var handler = new EliminarCentroCommandHandler(
            centros, asignaciones, alcance, unitOfWork, new CurrentUserServiceFalso(Guid.NewGuid()),
            new CaeManager.Application.Tests.Documentos.SerializacionAltasAcreditacionEmpresaFalsa(), new CaeManager.Application.Common.InvalidadorAlcanceInerte());

        var resultado = await handler.Handle(new EliminarCentroCommand(centro.Id), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        asignacion.EstaActiva.Should().BeTrue();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Eliminar_centros_en_lote_cierra_las_asignaciones_de_todos()
    {
        var primero = CrearCentro();
        var segundo = CrearCentro();
        var centros = new CentroRepositorioFalso();
        centros.Agregar(primero);
        centros.Agregar(segundo);
        var asignaciones = new AsignacionRepositorioFalso();
        var unaDelPrimero = Asignar(asignaciones, Guid.NewGuid(), primero.Id);
        var unaDelSegundo = Asignar(asignaciones, Guid.NewGuid(), segundo.Id);
        var unitOfWork = new UnitOfWorkFalso();
        var handler = new EliminarCentrosCommandHandler(
            centros, asignaciones, new AlcanceDatosServiceFalso(), unitOfWork, new CurrentUserServiceFalso(Guid.NewGuid()),
            new CaeManager.Application.Tests.Documentos.SerializacionAltasAcreditacionEmpresaFalsa(), new CaeManager.Application.Common.InvalidadorAlcanceInerte());

        var resultado = await handler.Handle(
            new EliminarCentrosCommand([primero.Id, segundo.Id]), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Eliminados.Should().Be(2);
        resultado.Valor.IdsEliminados.Should().BeEquivalentTo([primero.Id, segundo.Id]);
        unaDelPrimero.EstaActiva.Should().BeFalse();
        unaDelSegundo.EstaActiva.Should().BeFalse();
    }

    // ---------- Trabajador ----------

    [Fact]
    public async Task Eliminar_un_trabajador_cierra_sus_asignaciones_activas()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var trabajador = CrearTrabajador();
        var trabajadores = new TrabajadorRepositorioFalso();
        trabajadores.Agregar(trabajador);
        var asignaciones = new AsignacionRepositorioFalso();
        var asignacion = Asignar(asignaciones, trabajador.Id, Guid.NewGuid());
        var unitOfWork = new UnitOfWorkFalso();
        var tecnicos = new ProyectoTecnicoRepositorioFalso();
        var enObra = Tecnico(tecnicos, trabajador.Id);
        var enOtraObra = Tecnico(tecnicos, trabajador.Id);
        var deOtro = Tecnico(tecnicos, Guid.NewGuid());
        var handler = new EliminarTrabajadorCommandHandler(
            trabajadores, asignaciones, new BajaDeTecnicosDeTrabajador(tecnicos), new AlcanceDatosServiceFalso(), unitOfWork, new CurrentUserServiceFalso(Guid.NewGuid()),
            new TransaccionDeComandoFalsa(), new CandadoTrabajadorFalso());

        var resultado = await handler.Handle(
            new EliminarTrabajadorCommand(trabajador.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        asignacion.EstaActiva.Should().BeFalse();
        enObra.FechaBaja.Should().Be(DiaDeNegocio.Hoy());
        enObra.MotivoBaja.Should().Be(MotivoBajaProyectoTecnico.Desasignado, "reabrir la obra no lo devuelve");
        enOtraObra.EstaActivo.Should().BeFalse();
        deOtro.EstaActivo.Should().BeTrue();
    }

    [Fact]
    public async Task Eliminar_un_trabajador_no_mueve_la_baja_que_ya_tenia_y_admite_un_alta_futura()
    {
        var trabajador = CrearTrabajador();
        var trabajadores = new TrabajadorRepositorioFalso();
        trabajadores.Agregar(trabajador);
        var tecnicos = new ProyectoTecnicoRepositorioFalso();
        var yaDeBaja = Tecnico(tecnicos, trabajador.Id);
        var bajaAnterior = DiaDeNegocio.Hoy().AddDays(-10);
        yaDeBaja.DarDeBaja(bajaAnterior, MotivoBajaProyectoTecnico.CierreDelProyecto);
        var altaFutura = DiaDeNegocio.Hoy().AddDays(15);
        var conAltaFutura = Tecnico(tecnicos, trabajador.Id, altaFutura);
        var handler = new EliminarTrabajadorCommandHandler(
            trabajadores, new AsignacionRepositorioFalso(), new BajaDeTecnicosDeTrabajador(tecnicos), new AlcanceDatosServiceFalso(), new UnitOfWorkFalso(),
            new CurrentUserServiceFalso(Guid.NewGuid()),
            new TransaccionDeComandoFalsa(), new CandadoTrabajadorFalso());

        var resultado = await handler.Handle(new EliminarTrabajadorCommand(trabajador.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        yaDeBaja.FechaBaja.Should().Be(bajaAnterior);
        yaDeBaja.MotivoBaja.Should().Be(MotivoBajaProyectoTecnico.CierreDelProyecto);
        conAltaFutura.FechaBaja.Should().Be(altaFutura);
    }

    [Fact]
    public async Task Eliminar_un_trabajador_adelanta_las_bajas_que_tenia_con_fecha_futura()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var hoy = DiaDeNegocio.Hoy();
        var trabajador = CrearTrabajador();
        var trabajadores = new TrabajadorRepositorioFalso();
        trabajadores.Agregar(trabajador);
        var asignaciones = new AsignacionRepositorioFalso();
        var enCentro = Asignar(asignaciones, trabajador.Id, Guid.NewGuid());
        enCentro.DarDeBaja(hoy.AddDays(60));
        var tecnicos = new ProyectoTecnicoRepositorioFalso();
        var deBajaFutura = Tecnico(tecnicos, trabajador.Id);
        deBajaFutura.DarDeBaja(hoy.AddDays(60));
        var enObraConCierreFuturo = Tecnico(tecnicos, trabajador.Id);
        enObraConCierreFuturo.DarDeBajaPorCierre(hoy.AddDays(60), MotivoBajaProyectoTecnico.CierreDelProyecto);
        var handler = new EliminarTrabajadorCommandHandler(
            trabajadores, asignaciones, new BajaDeTecnicosDeTrabajador(tecnicos), new AlcanceDatosServiceFalso(), new UnitOfWorkFalso(),
            new CurrentUserServiceFalso(Guid.NewGuid()),
            new TransaccionDeComandoFalsa(), new CandadoTrabajadorFalso());

        (await handler.Handle(new EliminarTrabajadorCommand(trabajador.Id), CancellationToken.None)).EsExitoso.Should().BeTrue();

        enCentro.FechaBaja.Should().Be(hoy);
        deBajaFutura.FechaBaja.Should().Be(hoy);
        enObraConCierreFuturo.FechaBaja.Should().Be(hoy);
        enObraConCierreFuturo.MotivoBaja.Should().Be(MotivoBajaProyectoTecnico.Desasignado);

        // Reabrir la obra ya no encuentra una baja del cierre que mover.
        enObraConCierreFuturo.DeshacerBajaPorCierre(puedeVolver: false, hoy.AddDays(60));
        enObraConCierreFuturo.FechaBaja.Should().Be(hoy);
    }

    [Fact]
    public async Task Eliminar_un_centro_adelanta_la_baja_futura_de_sus_asignaciones()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var asignaciones = new AsignacionRepositorioFalso();
        var centroId = Guid.NewGuid();
        var futura = Asignar(asignaciones, Guid.NewGuid(), centroId);
        futura.DarDeBaja(DiaDeNegocio.Hoy().AddDays(60));
        var cumplida = Asignar(asignaciones, Guid.NewGuid(), centroId);
        cumplida.DarDeBaja(DiaDeNegocio.Hoy().AddDays(-1));

        (await CierreDeAsignaciones.PorCentroEliminadoAsync(asignaciones, centroId)).Should().Be(1);

        futura.FechaBaja.Should().Be(DiaDeNegocio.Hoy());
        cumplida.FechaBaja.Should().Be(DiaDeNegocio.Hoy().AddDays(-1));
    }

    [Fact]
    public async Task Eliminar_trabajadores_en_lote_cierra_las_asignaciones_de_todos()
    {
        var primero = CrearTrabajador("12345678Z");
        var segundo = CrearTrabajador("87654321X");
        var trabajadores = new TrabajadorRepositorioFalso();
        trabajadores.Agregar(primero);
        trabajadores.Agregar(segundo);
        var asignaciones = new AsignacionRepositorioFalso();
        var unaDelPrimero = Asignar(asignaciones, primero.Id, Guid.NewGuid());
        var unaDelSegundo = Asignar(asignaciones, segundo.Id, Guid.NewGuid());
        var unitOfWork = new UnitOfWorkFalso();
        var tecnicos = new ProyectoTecnicoRepositorioFalso();
        var primeroEnObra = Tecnico(tecnicos, primero.Id);
        var segundoEnObra = Tecnico(tecnicos, segundo.Id);
        var handler = new EliminarTrabajadoresCommandHandler(
            trabajadores, asignaciones, new BajaDeTecnicosDeTrabajador(tecnicos), new AlcanceDatosServiceFalso(), unitOfWork, new CurrentUserServiceFalso(Guid.NewGuid()),
            new TransaccionDeComandoFalsa(), new CandadoTrabajadorFalso());

        var resultado = await handler.Handle(
            new EliminarTrabajadoresCommand([primero.Id, segundo.Id]), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        primeroEnObra.EstaActivo.Should().BeFalse();
        segundoEnObra.EstaActivo.Should().BeFalse();
        unaDelPrimero.EstaActiva.Should().BeFalse();
        unaDelSegundo.EstaActiva.Should().BeFalse();
    }

    // ---------- La quinta ruta, la que el inventario de F5 no listaba ----------

    [Fact]
    public async Task Resolver_una_deteccion_ausente_desactivando_cierra_las_asignaciones()
    {
        var empresaId = Guid.NewGuid();
        var trabajador = Trabajador.DeEmpresa(empresaId, "Pedro", "Gómez Ruiz", "77189989B");
        var deteccion = DeteccionTrabajador.Ausente(
            Guid.NewGuid(), empresaId, trabajador.Id, trabajador.Nombre, trabajador.Apellidos, trabajador.Dni!);

        var detecciones = new DeteccionTrabajadorRepositorioFalso();
        detecciones.Agregar(deteccion);
        var trabajadores = new TrabajadorRepositorioFalso();
        trabajadores.Agregar(trabajador);
        var asignaciones = new AsignacionRepositorioFalso();
        var asignacion = Asignar(asignaciones, trabajador.Id, Guid.NewGuid());
        var unitOfWork = new UnitOfWorkFalso();
        var tecnicos = new ProyectoTecnicoRepositorioFalso();
        var enObra = Tecnico(tecnicos, trabajador.Id);
        var handler = new ResolverDeteccionAusenteCommandHandler(
            detecciones, trabajadores, asignaciones, new BajaDeTecnicosDeTrabajador(tecnicos), new AlcanceDatosServiceFalso(),
            new CurrentUserServiceFalso(Guid.NewGuid()), new TransaccionDeComandoFalsa(), unitOfWork,
            new CandadoTrabajadorFalso());

        var resultado = await handler.Handle(
            new ResolverDeteccionAusenteCommand(deteccion.Id, Desactivar: true), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        trabajador.EstaEliminado.Should().BeTrue();
        asignacion.EstaActiva.Should().BeFalse();
        enObra.EstaActivo.Should().BeFalse();
    }

    [Fact]
    public async Task Resolver_una_deteccion_ausente_manteniendo_no_cierra_nada()
    {
        // "Mantenido" no borra al trabajador —solo falta en ese documento—,
        // así que sus asignaciones siguen vivas. El cierre está atado al
        // borrado, no a la resolución de la detección.
        var empresaId = Guid.NewGuid();
        var trabajador = Trabajador.DeEmpresa(empresaId, "Pedro", "Gómez Ruiz", "77189989B");
        var deteccion = DeteccionTrabajador.Ausente(
            Guid.NewGuid(), empresaId, trabajador.Id, trabajador.Nombre, trabajador.Apellidos, trabajador.Dni!);

        var detecciones = new DeteccionTrabajadorRepositorioFalso();
        detecciones.Agregar(deteccion);
        var trabajadores = new TrabajadorRepositorioFalso();
        trabajadores.Agregar(trabajador);
        var asignaciones = new AsignacionRepositorioFalso();
        var asignacion = Asignar(asignaciones, trabajador.Id, Guid.NewGuid());
        var unitOfWork = new UnitOfWorkFalso();
        var tecnicos = new ProyectoTecnicoRepositorioFalso();
        var enObra = Tecnico(tecnicos, trabajador.Id);
        var handler = new ResolverDeteccionAusenteCommandHandler(
            detecciones, trabajadores, asignaciones, new BajaDeTecnicosDeTrabajador(tecnicos), new AlcanceDatosServiceFalso(),
            new CurrentUserServiceFalso(Guid.NewGuid()), new TransaccionDeComandoFalsa(), unitOfWork,
            new CandadoTrabajadorFalso());

        var resultado = await handler.Handle(
            new ResolverDeteccionAusenteCommand(deteccion.Id, Desactivar: false), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        trabajador.EstaEliminado.Should().BeFalse();
        asignacion.EstaActiva.Should().BeTrue();
        enObra.EstaActivo.Should().BeTrue();
    }
}
