using CaeManager.Application.Proyectos;
using CaeManager.Application.Tests.Asignaciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Trabajadores.Commands.ResolverDeteccionAusente;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Trabajadores;

public class ResolverDeteccionAusenteCommandHandlerTests
{
    private static ResolverDeteccionAusenteCommandHandler CrearHandler(
        DeteccionTrabajadorRepositorioFalso deteccionRepositorio, TrabajadorRepositorioFalso trabajadorRepositorio,
        UnitOfWorkFalso unitOfWork, Guid? usuarioActualId = null,
        AsignacionRepositorioFalso? asignaciones = null, bool sinIdentidad = false) =>
        new(deteccionRepositorio, trabajadorRepositorio, asignaciones ?? new AsignacionRepositorioFalso(), new BajaDeTecnicosDeTrabajador(new ProyectoTecnicoRepositorioFalso()),
            new AlcanceDatosServiceFalso(),
            new CurrentUserServiceFalso(sinIdentidad ? null : usuarioActualId ?? Guid.NewGuid()), new TransaccionDeComandoFalsa(), unitOfWork,
            new CandadoTrabajadorFalso());

    /// <summary>
    /// D-4 (#2005): la baja tiene un autor de persona. Sin identidad se guardaba <c>Guid.Empty</c> como autor; ahora la
    /// orden falla antes de tocar nada, como EliminarTrabajador. El control es el mismo caso con identidad: baja, con
    /// ese usuario como autor. Codex r3 (#2266): una identidad con el identificador todo ceros tampoco vale, porque se
    /// guardaría <c>Guid.Empty</c> como autor igual.
    /// </summary>
    [Theory]
    [InlineData("ninguna")]
    [InlineData("ceros")]
    [InlineData("valida")]
    public async Task Sin_identidad_no_da_de_baja_ni_guarda_un_autor_vacio(string identidad)
    {
        var sinIdentidad = identidad != "valida";
        var empresaId = Guid.NewGuid();
        var usuarioId = identidad == "ceros" ? Guid.Empty : Guid.NewGuid();
        var trabajador = Trabajador.DeEmpresa(empresaId, "Pedro", "Gomez Ruiz", "77189989B");
        var deteccion = DeteccionTrabajador.Ausente(Guid.NewGuid(), empresaId, trabajador.Id, trabajador.Nombre, trabajador.Apellidos, trabajador.Dni!);
        var deteccionRepositorio = new DeteccionTrabajadorRepositorioFalso();
        deteccionRepositorio.Agregar(deteccion);
        var trabajadorRepositorio = new TrabajadorRepositorioFalso();
        trabajadorRepositorio.Agregar(trabajador);
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandler(deteccionRepositorio, trabajadorRepositorio, unitOfWork, usuarioId, sinIdentidad: identidad == "ninguna");

        var resultado = await handler.Handle(new ResolverDeteccionAusenteCommand(deteccion.Id, Desactivar: true), CancellationToken.None);

        if (sinIdentidad)
        {
            resultado.EsFallido.Should().BeTrue();
            resultado.Error.Codigo.Should().Be("Deteccion.SinIdentidad");
            trabajador.EstaEliminado.Should().BeFalse("sin saber quién la pide, la baja no se aplica");
            trabajador.EliminadoPorUsuarioId.Should().BeNull();
            deteccion.Resuelta.Should().BeFalse("la detección sigue pendiente para quien sí pueda resolverla");
            unitOfWork.VecesGuardado.Should().Be(0);
        }
        else
        {
            resultado.Valor.Should().Be(ResultadoResolucionAusente.DadoDeBaja);
            trabajador.EliminadoPorUsuarioId.Should().Be(usuarioId, "control: con identidad, el autor es quien resolvió");
        }
    }

    [Fact]
    public async Task Desactivar_da_de_baja_al_trabajador_y_resuelve_la_deteccion()
    {
        var empresaId = Guid.NewGuid();
        var trabajador = Trabajador.DeEmpresa(empresaId, "Pedro", "Gomez Ruiz", "77189989B");
        var deteccion = DeteccionTrabajador.Ausente(Guid.NewGuid(), empresaId, trabajador.Id, trabajador.Nombre, trabajador.Apellidos, trabajador.Dni!);

        var deteccionRepositorio = new DeteccionTrabajadorRepositorioFalso();
        deteccionRepositorio.Agregar(deteccion);
        var trabajadorRepositorio = new TrabajadorRepositorioFalso();
        trabajadorRepositorio.Agregar(trabajador);
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandler(deteccionRepositorio, trabajadorRepositorio, unitOfWork);

        var resultado = await handler.Handle(new ResolverDeteccionAusenteCommand(deteccion.Id, Desactivar: true), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        trabajador.EstaEliminado.Should().BeTrue();
        resultado.Valor.Should().Be(ResultadoResolucionAusente.DadoDeBaja);
        deteccion.AccionTomada.Should().Be("Desactivado");
    }

    [Fact]
    public async Task Sin_desactivar_el_trabajador_se_mantiene_activo()
    {
        var empresaId = Guid.NewGuid();
        var trabajador = Trabajador.DeEmpresa(empresaId, "Pedro", "Gomez Ruiz", "77189989B");
        var deteccion = DeteccionTrabajador.Ausente(Guid.NewGuid(), empresaId, trabajador.Id, trabajador.Nombre, trabajador.Apellidos, trabajador.Dni!);

        var deteccionRepositorio = new DeteccionTrabajadorRepositorioFalso();
        deteccionRepositorio.Agregar(deteccion);
        var trabajadorRepositorio = new TrabajadorRepositorioFalso();
        trabajadorRepositorio.Agregar(trabajador);
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandler(deteccionRepositorio, trabajadorRepositorio, unitOfWork);

        var resultado = await handler.Handle(new ResolverDeteccionAusenteCommand(deteccion.Id, Desactivar: false), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        trabajador.EstaEliminado.Should().BeFalse();
        resultado.Valor.Should().Be(ResultadoResolucionAusente.Mantenido);
        deteccion.AccionTomada.Should().Be("Mantenido");
    }

    [Fact]
    public async Task Falla_si_la_deteccion_ya_estaba_resuelta()
    {
        var empresaId = Guid.NewGuid();
        var trabajador = Trabajador.DeEmpresa(empresaId, "Pedro", "Gomez Ruiz", "77189989B");
        var deteccion = DeteccionTrabajador.Ausente(Guid.NewGuid(), empresaId, trabajador.Id, trabajador.Nombre, trabajador.Apellidos, trabajador.Dni!);
        deteccion.Resolver("Mantenido");

        var deteccionRepositorio = new DeteccionTrabajadorRepositorioFalso();
        deteccionRepositorio.Agregar(deteccion);
        var handler = CrearHandler(deteccionRepositorio, new TrabajadorRepositorioFalso(), new UnitOfWorkFalso());

        var resultado = await handler.Handle(new ResolverDeteccionAusenteCommand(deteccion.Id, Desactivar: true), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Deteccion.YaResuelta");
    }

    [Fact]
    public async Task Una_deteccion_resuelta_fuera_de_cartera_responde_como_una_inexistente()
    {
        var empresaId = Guid.NewGuid();
        var trabajador = Trabajador.DeEmpresa(empresaId, "Pedro", "Gomez Ruiz", "77189989B");
        var deteccion = DeteccionTrabajador.Ausente(Guid.NewGuid(), empresaId, trabajador.Id, trabajador.Nombre, trabajador.Apellidos, trabajador.Dni!);
        deteccion.Resolver("Mantenido");
        var deteccionRepositorio = new DeteccionTrabajadorRepositorioFalso();
        deteccionRepositorio.Agregar(deteccion);
        var trabajadorRepositorio = new TrabajadorRepositorioFalso();
        trabajadorRepositorio.Agregar(trabajador);
        var unitOfWork = new UnitOfWorkFalso();
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsParaGestion: [Guid.NewGuid()]);
        var handler = new ResolverDeteccionAusenteCommandHandler(deteccionRepositorio, trabajadorRepositorio,
            new AsignacionRepositorioFalso(), new BajaDeTecnicosDeTrabajador(new ProyectoTecnicoRepositorioFalso()), alcance, new CurrentUserServiceFalso(Guid.NewGuid()), new TransaccionDeComandoFalsa(), unitOfWork,
            new CandadoTrabajadorFalso());

        var fueraDeCartera = await handler.Handle(new ResolverDeteccionAusenteCommand(deteccion.Id, Desactivar: true), CancellationToken.None);
        var inexistente = await handler.Handle(new ResolverDeteccionAusenteCommand(Guid.NewGuid(), Desactivar: true), CancellationToken.None);

        inexistente.Error.Codigo.Should().Be("Deteccion.NoEncontrada");
        fueraDeCartera.Error.Should().Be(inexistente.Error);
        deteccion.Resuelta.Should().BeTrue();
        deteccion.AccionTomada.Should().Be("Mantenido");
        trabajador.EstaEliminado.Should().BeFalse();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>
    /// La rama que antes mentía. El repositorio real lee de un conjunto con el
    /// filtro global de borrado lógico, así que un trabajador ya dado de baja
    /// sale nulo; aquí se simula no dándolo de alta en el repositorio falso.
    /// Antes esa rama devolvía el mismo éxito que una baja real y registraba
    /// "Mantenido", que tampoco era cierto.
    /// </summary>
    [Fact]
    public async Task Si_el_trabajador_ya_no_estaba_activo_no_se_presenta_como_una_baja()
    {
        var empresaId = Guid.NewGuid();
        var deteccion = DeteccionTrabajador.Ausente(Guid.NewGuid(), empresaId, Guid.NewGuid(), "Pedro", "Gomez Ruiz", "77189989B");

        var deteccionRepositorio = new DeteccionTrabajadorRepositorioFalso();
        deteccionRepositorio.Agregar(deteccion);
        var handler = CrearHandler(deteccionRepositorio, new TrabajadorRepositorioFalso(), new UnitOfWorkFalso());

        var resultado = await handler.Handle(new ResolverDeteccionAusenteCommand(deteccion.Id, Desactivar: true), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("la detección ya no tiene sentido y se cierra: no es un error de quien la revisa");
        resultado.Valor.Should().Be(ResultadoResolucionAusente.YaNoEstabaActivo,
            "si no, la pantalla anunciaría «dado de baja» por una baja que esta operación no hizo");
        deteccion.Resuelta.Should().BeTrue();
        deteccion.AccionTomada.Should().Be("YaNoActivo", "registrar «Mantenido» diría que alguien decidió conservarlo");
    }
}
