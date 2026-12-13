using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ControlAcceso.Queries.ObtenerCentrosDeControlAccesoDeUsuario;
using CaeManager.Application.Inbound.ControlAcceso.Queries.ObtenerMisCentrosDeControlAcceso;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Usuarios;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Inbound.ControlAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ControlAcceso;

public class RolVigenteDePorteriaTests
{
    [Fact]
    public async Task Al_pasar_a_Gestor_CAE_las_asignaciones_residuales_no_dan_Centros_de_porteria()
    {
        var usuario = new Usuario();
        var capacidad = new AutorizacionInbound(usuario);
        var centros = new CentrosQueryContextFalso();
        var dentro = new Centro(Guid.NewGuid(), Guid.NewGuid(), "Planta Norte");
        var fuera = new Centro(Guid.NewGuid(), Guid.NewGuid(), "Planta Sur");
        centros.ListaCentros.AddRange([dentro, fuera]);
        var asignaciones = new Asignaciones(new(usuario.Id, dentro.Id), new(usuario.Id, fuera.Id));
        var selector = new ObtenerMisCentrosDeControlAccesoQueryHandler(asignaciones, centros, usuario, capacidad);

        (await selector.Handle(new(), default)).Select(c => c.CentroId).Should().BeEquivalentTo([dentro.Id, fuera.Id]);

        // Mutación A09: comprobar solo ControlarAcceso devuelve ambas filas, incluso la de otro Cliente empresarial.
        usuario.Rol = "GestorCae";
        (await capacidad.TieneAsync(CapacidadInbound.ControlarAcceso, default)).Should().BeTrue();
        var ambito = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsParaGestion: [dentro.Id]);
        var gestion = new ObtenerCentrosDeControlAccesoDeUsuarioQueryHandler(asignaciones, centros, ambito, capacidad);
        (await gestion.Handle(new(usuario.Id), default)).Should().ContainSingle().Which.CentroId.Should().Be(dentro.Id);
        (await selector.Handle(new(), default)).Should().BeEmpty();
    }

    private sealed class Usuario : ICurrentUserService
    {
        public Guid Id { get; } = Guid.NewGuid();
        public string Rol { get; set; } = AutoridadSobreCuentas.RolControlAcceso;
        private readonly Guid _tenant = Guid.NewGuid();
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Id);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(Rol);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(Rol);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(_tenant);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(PapelActivo.TenantDeOrigen);
    }

    private sealed class Asignaciones(params UsuarioControlAccesoCentro[] filas) : IUsuarioControlAccesoCentroRepository
    {
        public Task BloquearVigenciaDeCentrosAsync(IReadOnlyCollection<Guid> centroIds) => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<Guid, (string Nombre, Guid ClienteEmpresarialId)>> CentrosDeBajaAsignadosAsync(
            IReadOnlyCollection<Guid> centrosAsignados, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<Guid, (string Nombre, Guid ClienteEmpresarialId)>>(new Dictionary<Guid, (string, Guid)>());

        public Task<IReadOnlyDictionary<Guid, string>> CentrosDeBajaConEntradasAbiertasAsync(
            IReadOnlyCollection<Guid> centrosAsignados, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> CentroVigenteAsync(Guid centroId, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<IReadOnlyList<UsuarioControlAccesoCentro>> ObtenerDeUsuarioAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<UsuarioControlAccesoCentro>>(filas.Where(f => f.UsuarioId == usuarioId).ToList());

        public Task BloquearDeUsuarioAsync(Guid tenantId, Guid usuarioId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public void Agregar(UsuarioControlAccesoCentro asignacion) => throw new NotSupportedException();
        public void Retirar(UsuarioControlAccesoCentro asignacion) => throw new NotSupportedException();
    }
}
