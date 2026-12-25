using CaeManager.Application.Tests.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Vehiculos.Commands.GuardarNotaInternaVehiculo;
using CaeManager.Domain.Common;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Vehiculos;
using CaeManager.Application.Vehiculos.Queries.ObtenerVehiculoPorId;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Vehiculos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Vehiculos;

/// <summary>
/// El corte de lectura de la «Nota interna» en <see cref="ObtenerVehiculoPorIdQueryHandler"/>. La página Vehículo 360
/// solo admite a los roles del equipo, pero la consulta responde por alcance y la envían más llamadores que la
/// página: el corte va en Application, porque lo que este handler no entrega no puede pintarlo nadie.
/// </summary>
public class ObtenerVehiculoPorIdNotaInternaTests
{
    private const string Nota = "Aparca en la nave 2. Las llaves las tiene Leire.";

    private sealed class VehiculosFalso(Vehiculo vehiculo) : IVehiculosQueryContext
    {
        public IQueryable<Vehiculo> Vehiculos => new TestAsyncQueryable<Vehiculo>(new[] { vehiculo }.AsQueryable());
    }

    private sealed class SinDocumentos : ICalculoEstadoDocumentalService
    {
        public Task<IReadOnlyList<EstadoDocumento>> CalcularEstadosDeDocumentosDeVehiculoAsync(Guid vehiculoId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<EstadoDocumento>>([]);

        public Task<IReadOnlyDictionary<Guid, EstadoDocumento>> CalcularPeorEstadoAsync(
            AmbitoAplicacion ambito, IReadOnlyList<Guid> propietarioIds, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyDictionary<Guid, DesgloseDocumentalDto>> CalcularDesgloseAsync(
            AmbitoAplicacion ambito, IReadOnlyList<Guid> propietarioIds, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private static (ObtenerVehiculoPorIdQueryHandler Handler, Vehiculo Vehiculo) Montar(string? rol, string? nota = Nota, CaeManager.Application.Plataforma.SesionPrivilegiadaActiva? sesion = null,
        IReadOnlyList<Guid>? trabajadorIdsVisibles = null)
    {
        var empresa = new Empresa("Montajes Skynet S.L.");
        var empresas = new EmpresasQueryContextFalso();
        empresas.ListaEmpresas.Add(empresa);

        var vehiculo = Vehiculo.DeEmpresa(empresa.Id, "Camión grúa", "Iveco Daily", "9012 GHI");
        vehiculo.FijarNotaInterna(nota);

        var handler = new ObtenerVehiculoPorIdQueryHandler(
            empresas, new VehiculosFalso(vehiculo), new AlcanceDatosServiceFalso(vehiculoIdsVisibles: [vehiculo.Id], trabajadorIdsVisibles: trabajadorIdsVisibles),
            new SinDocumentos(), PoliticaNotaInternaPruebas.Con(rol, sesion));

        return (handler, vehiculo);
    }

    /// <summary>Una Empresa eliminada no sale en el contexto (filtro global): la ficha del Vehículo abre igual.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_la_Empresa_eliminada_la_ficha_abre_y_lo_dice(bool deEmpresa)
    {
        var vehiculo = deEmpresa
            ? Vehiculo.DeEmpresa(Guid.NewGuid(), "Camión grúa", "Iveco Daily", "9012 GHI")
            : Vehiculo.DeSubcontrata(Guid.NewGuid(), "Camión grúa", "Iveco Daily", "9012 GHI");
        var handler = new ObtenerVehiculoPorIdQueryHandler(
            new EmpresasQueryContextFalso(), new VehiculosFalso(vehiculo),
            new AlcanceDatosServiceFalso(vehiculoIdsVisibles: [vehiculo.Id]), new SinDocumentos(),
            PoliticaNotaInternaPruebas.Con("GestorCae"));

        var dto = await handler.Handle(new ObtenerVehiculoPorIdQuery(vehiculo.Id), CancellationToken.None);

        dto!.EmpleadorNombre.Should().Be("Empresa eliminada");
        dto.EmpleadorEliminado.Should().BeTrue();
    }

    [Fact]
    public async Task La_ficha_entrega_los_siete_campos_sin_depender_de_la_nota_interna()
    {
        var (handler, vehiculo) = Montar("Cliente");
        vehiculo.ActualizarFicha("Grúa", "Renting", "Última el 11/11/2025", "Registrada", "Nostromo", "AU-1", "Pagado");
        var dto = await handler.Handle(new(vehiculo.Id), CancellationToken.None);
        new[] { dto!.Tipo, dto.Titularidad, dto.RevisionGrua, dto.DeclaracionCe, dto.Aseguradora, dto.Poliza, dto.Recibo }
            .Should().Equal("Grúa", "Renting", "Última el 11/11/2025", "Registrada", "Nostromo", "AU-1", "Pagado");
        dto.Notas.Should().BeNull();
    }

    [Fact]
    public async Task Los_conductores_del_detalle_respetan_cartera_soft_delete_y_tenant()
    {
        var visible = CaeManager.Domain.Trabajadores.Trabajador.DeEmpresa(Guid.NewGuid(), "Raúl", "Ortega", "12345678Z");
        var oculto = CaeManager.Domain.Trabajadores.Trabajador.DeEmpresa(Guid.NewGuid(), "Hugo", "Marín", "12345678Z");
        var eliminado = CaeManager.Domain.Trabajadores.Trabajador.DeEmpresa(Guid.NewGuid(), "Luis", "Marín", "12345678Z");
        var ajeno = CaeManager.Domain.Trabajadores.Trabajador.DeEmpresa(Guid.NewGuid(), "Ana", "Marín", "12345678Z");
        eliminado.MarcarComoEliminado(Guid.NewGuid());
        typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(ajeno, Guid.NewGuid());
        var (handler, vehiculo) = Montar("GestorCae", trabajadorIdsVisibles: [visible.Id, eliminado.Id, ajeno.Id]);
        foreach (var t in new[] { visible, oculto, eliminado, ajeno })
        {
            vehiculo.AutorizarConductor(t.Id);
            typeof(VehiculoTrabajador).GetProperty(nameof(VehiculoTrabajador.Trabajador))!
                .SetValue(vehiculo.Conductores.Single(c => c.TrabajadorId == t.Id), t);
        }
        var dto = await handler.Handle(new(vehiculo.Id), CancellationToken.None);
        dto!.Conductores.Should().ContainSingle().Which.Should().Be(new ConductorVehiculoDto(visible.Id, "Raúl Ortega"));
    }

    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    [InlineData("CoordinadorCae")]
    [InlineData("GestorCae")]
    [InlineData("Consulta")]
    public async Task El_equipo_recibe_la_nota(string rol)
    {
        var (handler, vehiculo) = Montar(rol);

        var dto = await handler.Handle(new ObtenerVehiculoPorIdQuery(vehiculo.Id), CancellationToken.None);

        dto.Should().NotBeNull();
        dto!.NotaInternaVisible.Should().BeTrue();
        dto.Notas.Should().Be(Nota);
    }

    /// <summary>Soporte TALVEG con sesión de acceso total: sin rol de negocio, ve la nota como el equipo.</summary>
    [Fact]
    public async Task Sesion_privilegiada_con_acceso_total_ve_la_nota_sin_rol()
    {
        var (handler, vehiculo) = Montar(null, sesion: PoliticaNotaInternaPruebas.Sesion(CaeManager.Domain.Plataforma.CapacidadPrivilegio.SoporteLectura));

        var dto = await handler.Handle(new ObtenerVehiculoPorIdQuery(vehiculo.Id), CancellationToken.None);

        dto!.NotaInternaVisible.Should().BeTrue();
        dto.Notas.Should().Be(Nota);
    }

    [Fact]
    public async Task El_equipo_ve_la_tarjeta_aunque_el_vehiculo_no_tenga_nota()
    {
        var (handler, vehiculo) = Montar("GestorCae", nota: null);

        var dto = await handler.Handle(new ObtenerVehiculoPorIdQuery(vehiculo.Id), CancellationToken.None);

        dto!.NotaInternaVisible.Should().BeTrue();
        dto.Notas.Should().BeNull();
    }

    /// <summary>
    /// Con el vehículo en su alcance, quien no es del equipo recibe todo lo demás: lo único que no viaja es la nota,
    /// y el indicador le dice a quien pinte que no enseñe la tarjeta.
    /// </summary>
    [Theory]
    [InlineData("Cliente")]
    [InlineData("RolQueNoExiste")]
    [InlineData("")]
    [InlineData(null)]
    public async Task Ni_el_usuario_de_Cliente_ni_un_rol_nulo_o_desconocido_reciben_la_nota(string? rol)
    {
        var (handler, vehiculo) = Montar(rol);

        var dto = await handler.Handle(new ObtenerVehiculoPorIdQuery(vehiculo.Id), CancellationToken.None);

        dto.Should().NotBeNull("la ficha sí se lee: el corte es solo de la nota");
        dto!.Nombre.Should().Be("Camión grúa");
        dto.NotaInternaVisible.Should().BeFalse();
        dto.Notas.Should().BeNull();
    }

    /// <summary>
    /// Quien puede guardar la nota del vehículo tiene que haberla visto: si un rol con escritura quedara fuera de la
    /// lista de lectura, el editor se abriría vacío y «Guardar» borraría una nota que nadie le enseñó. Se mide con
    /// el handler, rol a rol de la lista real de <c>AutorizacionEscrituraBehavior</c>: un rol de escritura nuevo que
    /// esta consulta no entregue pone el test en rojo, venga la lista de lectura de donde venga.
    /// </summary>
    [Fact]
    public async Task Todo_rol_que_puede_guardar_la_nota_del_vehiculo_la_recibe_al_leer()
    {
        var rolesConEscritura = AutorizacionEscrituraBehavior<GuardarNotaInternaVehiculoCommand, Result>.RolesConEscritura;
        rolesConEscritura.Should().NotBeEmpty("con la lista real vacía, el bucle de abajo no mediría nada");

        foreach (var rol in rolesConEscritura)
        {
            var (handler, vehiculo) = Montar(rol);

            var dto = await handler.Handle(new ObtenerVehiculoPorIdQuery(vehiculo.Id), CancellationToken.None);

            dto!.NotaInternaVisible.Should().BeTrue($"{rol} puede guardar la nota");
            dto.Notas.Should().Be(Nota);
        }
    }
}
