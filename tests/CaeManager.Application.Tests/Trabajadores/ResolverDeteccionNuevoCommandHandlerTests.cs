using CaeManager.Application.Common;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Trabajadores.Commands.ResolverDeteccionNuevo;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.Application.Tests.Trabajadores;

public class ResolverDeteccionNuevoCommandHandlerTests
{
    private static ResolverDeteccionNuevoCommandHandler CrearHandler(
        DeteccionTrabajadorRepositorioFalso deteccionRepositorio, TrabajadorRepositorioFalso trabajadorRepositorio, UnitOfWorkFalso unitOfWork) =>
        new(deteccionRepositorio, trabajadorRepositorio, new AlcanceDatosServiceFalso(), new TransaccionDeComandoFalsa(), unitOfWork);

    [Fact]
    public async Task Crear_da_de_alta_al_trabajador_y_resuelve_la_deteccion()
    {
        var empresaId = Guid.NewGuid();
        var deteccion = DeteccionTrabajador.Nuevo(Guid.NewGuid(), empresaId, "Ana", "Lopez Diaz", "77189989B");

        var deteccionRepositorio = new DeteccionTrabajadorRepositorioFalso();
        deteccionRepositorio.Agregar(deteccion);
        var trabajadorRepositorio = new TrabajadorRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandler(deteccionRepositorio, trabajadorRepositorio, unitOfWork);

        var resultado = await handler.Handle(new ResolverDeteccionNuevoCommand(deteccion.Id, Crear: true), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        trabajadorRepositorio.Trabajadores.Should().ContainSingle(t => t.Dni == "77189989B" && t.EmpresaId == empresaId);
        deteccion.Resuelta.Should().BeTrue();
        deteccion.AccionTomada.Should().Be("Creado");
    }

    [Fact]
    public async Task Sin_crear_solo_descarta_la_deteccion()
    {
        var deteccion = DeteccionTrabajador.Nuevo(Guid.NewGuid(), Guid.NewGuid(), "Ana", "Lopez Diaz", "77189989B");
        var deteccionRepositorio = new DeteccionTrabajadorRepositorioFalso();
        deteccionRepositorio.Agregar(deteccion);
        var trabajadorRepositorio = new TrabajadorRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandler(deteccionRepositorio, trabajadorRepositorio, unitOfWork);

        var resultado = await handler.Handle(new ResolverDeteccionNuevoCommand(deteccion.Id, Crear: false), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        trabajadorRepositorio.Trabajadores.Should().BeEmpty();
        deteccion.AccionTomada.Should().Be("Descartado");
    }

    [Fact]
    public async Task Falla_si_ya_existe_un_trabajador_con_ese_dni()
    {
        var empresaId = Guid.NewGuid();
        var deteccion = DeteccionTrabajador.Nuevo(Guid.NewGuid(), empresaId, "Ana", "Lopez Diaz", "77189989B");
        var deteccionRepositorio = new DeteccionTrabajadorRepositorioFalso();
        deteccionRepositorio.Agregar(deteccion);
        var trabajadorRepositorio = new TrabajadorRepositorioFalso();
        trabajadorRepositorio.Agregar(Trabajador.DeEmpresa(empresaId, "Otro", "Ya Existente", "77189989B"));
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandler(deteccionRepositorio, trabajadorRepositorio, unitOfWork);

        var resultado = await handler.Handle(new ResolverDeteccionNuevoCommand(deteccion.Id, Crear: true), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Deteccion.DniDuplicado");
        deteccion.Resuelta.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_documento_de_la_papelera_solo_la_nombra_a_quien_alcanza_el_Tenant_entero(bool tenantEntero)
    {
        var deteccion = DeteccionTrabajador.Nuevo(Guid.NewGuid(), Guid.NewGuid(), "Ana", "Lopez Diaz", "77.189.989-b");
        var detecciones = new DeteccionTrabajadorRepositorioFalso();
        detecciones.Agregar(deteccion);
        var trabajadores = new TrabajadorRepositorioFalso { DnisEnPapelera = { "77189989B" } };
        var unitOfWork = new UnitOfWorkFalso();
        var alcance = new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, empresaIdsParaGestion: [deteccion.EmpresaId], alcanzaElTenantEntero: tenantEntero);
        var handler = new ResolverDeteccionNuevoCommandHandler(detecciones, trabajadores, alcance, new TransaccionDeComandoFalsa(), unitOfWork);

        var enPapelera = await handler.Handle(new ResolverDeteccionNuevoCommand(deteccion.Id, Crear: true), CancellationToken.None);
        trabajadores.DnisEnPapelera.Clear();
        trabajadores.Agregar(Trabajador.DeEmpresa(Guid.NewGuid(), "Otra", "Persona", "77189989B"));
        var activo = await handler.Handle(new ResolverDeteccionNuevoCommand(deteccion.Id, Crear: true), CancellationToken.None);

        enPapelera.Error.Codigo.Should().Be("Deteccion.DniDuplicado");
        activo.Error.Mensaje.Should().Be("Ya existe un trabajador con este DNI — revisa el listado de trabajadores.");
        if (tenantEntero)
            enPapelera.Error.Mensaje.Should().Be("Ya existe un Trabajador con ese documento en la papelera. Un Administrador puede restaurarlo desde Auditoría.");
        else
            enPapelera.Error.Should().Be(activo.Error);
        deteccion.Resuelta.Should().BeFalse();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Fuera_de_cartera_un_documento_de_la_papelera_no_se_llega_a_consultar()
    {
        var deteccion = DeteccionTrabajador.Nuevo(Guid.NewGuid(), Guid.NewGuid(), "Ana", "Lopez Diaz", "77189989B");
        var detecciones = new DeteccionTrabajadorRepositorioFalso();
        detecciones.Agregar(deteccion);
        var trabajadores = new TrabajadorRepositorioFalso { DnisEnPapelera = { "77189989B" } };
        var handler = new ResolverDeteccionNuevoCommandHandler(detecciones, trabajadores,
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsParaGestion: []), new TransaccionDeComandoFalsa(), new UnitOfWorkFalso());

        var resultado = await handler.Handle(new ResolverDeteccionNuevoCommand(deteccion.Id, Crear: true), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Deteccion.NoEncontrada");
        trabajadores.DnisConsultadosEnPapelera.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_documento_registrado_a_la_vez_por_otra_operacion_responde_como_duplicado()
    {
        var deteccion = DeteccionTrabajador.Nuevo(Guid.NewGuid(), Guid.NewGuid(), "Ana", "Lopez Diaz", "77189989B");
        var detecciones = new DeteccionTrabajadorRepositorioFalso();
        detecciones.Agregar(deteccion);
        var unitOfWork = new UnitOfWorkFalso
        {
            ExcepcionAlGuardar = new IdentidadDuplicadaException(IdentidadUnica.DocumentoTrabajador, new DbUpdateException())
        };

        var resultado = await CrearHandler(detecciones, new TrabajadorRepositorioFalso(), unitOfWork)
            .Handle(new ResolverDeteccionNuevoCommand(deteccion.Id, Crear: true), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Deteccion.DniDuplicado");
        resultado.Error.Mensaje.Should().Be("Ya existe un trabajador con este DNI — revisa el listado de trabajadores.");
    }

    [Fact]
    public async Task Falla_si_la_deteccion_ya_estaba_resuelta()
    {
        var deteccion = DeteccionTrabajador.Nuevo(Guid.NewGuid(), Guid.NewGuid(), "Ana", "Lopez Diaz", "77189989B");
        deteccion.Resolver("Descartado");
        var deteccionRepositorio = new DeteccionTrabajadorRepositorioFalso();
        deteccionRepositorio.Agregar(deteccion);
        var handler = CrearHandler(deteccionRepositorio, new TrabajadorRepositorioFalso(), new UnitOfWorkFalso());

        var resultado = await handler.Handle(new ResolverDeteccionNuevoCommand(deteccion.Id, Crear: true), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Deteccion.YaResuelta");
    }

    [Fact]
    public async Task Una_deteccion_resuelta_fuera_de_cartera_responde_como_una_inexistente()
    {
        var deteccion = DeteccionTrabajador.Nuevo(Guid.NewGuid(), Guid.NewGuid(), "Ana", "Lopez Diaz", "77189989B");
        deteccion.Resolver("Descartado");
        var deteccionRepositorio = new DeteccionTrabajadorRepositorioFalso();
        deteccionRepositorio.Agregar(deteccion);
        var trabajadorRepositorio = new TrabajadorRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsParaGestion: [Guid.NewGuid()]);
        var handler = new ResolverDeteccionNuevoCommandHandler(deteccionRepositorio, trabajadorRepositorio, alcance, new TransaccionDeComandoFalsa(), unitOfWork);

        var fueraDeCartera = await handler.Handle(new ResolverDeteccionNuevoCommand(deteccion.Id, Crear: true), CancellationToken.None);
        var inexistente = await handler.Handle(new ResolverDeteccionNuevoCommand(Guid.NewGuid(), Crear: true), CancellationToken.None);

        inexistente.Error.Codigo.Should().Be("Deteccion.NoEncontrada");
        fueraDeCartera.Error.Should().Be(inexistente.Error);
        deteccion.Resuelta.Should().BeTrue();
        deteccion.AccionTomada.Should().Be("Descartado");
        trabajadorRepositorio.Trabajadores.Should().BeEmpty();
        unitOfWork.VecesGuardado.Should().Be(0);
    }
}
