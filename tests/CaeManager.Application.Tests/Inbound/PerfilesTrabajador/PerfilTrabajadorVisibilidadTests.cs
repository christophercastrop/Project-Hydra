using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.PerfilesTrabajador.Commands.DeclararPerfilTrabajador;
using CaeManager.Application.Inbound.Senales;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Application.Tests.Inbound.PerfilesTrabajador;

public class PerfilTrabajadorVisibilidadTests
{
    [Fact]
    public async Task Un_Trabajador_existente_no_visible_no_admite_declaracion()
    {
        var trabajador = Guid.NewGuid();
        var usuario = new AdministradorDelTenantTec();
        var repositorio = new Repositorio(trabajador);
        var guardado = new UnitOfWorkFalso();
        var senales = new Senalizador();
        var solicitud = new DeclararPerfilTrabajadorCommand(trabajador, "montador", ["soldadura"], ["polvo"], "01234567890123");

        DeclararPerfilTrabajadorCommandHandler Handler(params Guid[] visibles) =>
            new(new AutorizacionInbound(usuario), usuario,
                new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: visibles),
                repositorio, guardado, new TransaccionDeComandoFalsa(), senales,
                new Configuracion.TenantActualFijo(Guid.NewGuid()), new InvalidadorAlcanceInerte(),
                NullLogger<DeclararPerfilTrabajadorCommandHandler>.Instance);

        var ausente = Guid.NewGuid();
        var inexistente = await Handler(ausente).Handle(solicitud with { TrabajadorId = ausente }, CancellationToken.None);
        var oculto = await Handler().Handle(solicitud, CancellationToken.None);

        inexistente.Error.Should().Be(DeclararPerfilTrabajadorErrores.TrabajadorNoEncontrado);
        oculto.Error.Should().Be(inexistente.Error);
        repositorio.Perfil.Should().BeNull();
        guardado.VecesGuardado.Should().Be(0);
        senales.Enviadas.Should().BeEmpty();

        var visible = await Handler(trabajador).Handle(solicitud, CancellationToken.None);
        visible.EsExitoso.Should().BeTrue();
        guardado.VecesGuardado.Should().Be(1);
        senales.Enviadas.Should().Equal(trabajador);
    }

    private sealed class AdministradorDelTenantTec()
        : CurrentUserServiceFalso(Guid.NewGuid(), "Administrador", Guid.NewGuid()), ICurrentUserService
    {
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(PapelActivo.TenantDeOrigen);
    }

    private sealed class Repositorio(Guid trabajador) : IPerfilTrabajadorRepository
    {
        public PerfilTrabajador? Perfil { get; private set; }

        public Task<bool> ExisteTrabajadorDelTenantAsync(Guid trabajadorId, CancellationToken cancellationToken) =>
            Task.FromResult(trabajadorId == trabajador);

        public Task<bool> ActividadesActivasAsync(IReadOnlyList<string> codigosActividades, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<bool> RiesgosActivosAsync(IReadOnlyList<string> codigosRiesgos, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<DateOnly?> BloquearYObtenerHoyAsync(Guid trabajadorId, CancellationToken cancellationToken) =>
            Task.FromResult<DateOnly?>(trabajadorId == trabajador ? DiaDeNegocio.Hoy(TimeProvider.System) : null);

        public Task<bool> CoincideVersionGuardadaAsync(PerfilTrabajador esperada, CancellationToken cancellationToken) =>
            Task.FromResult(ReferenceEquals(Perfil, esperada));

        public Task<IReadOnlyList<DeclaracionPerfilTrabajador>> ObtenerDosUltimasAsync(Guid trabajadorId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PerfilTrabajador?> ObtenerUltimaAsync(Guid trabajadorId, CancellationToken cancellationToken) =>
            Task.FromResult(Perfil);

        public void Agregar(PerfilTrabajador perfil) => Perfil = perfil;
    }

    private sealed class Senalizador : ISenalizadorInbound
    {
        public List<Guid> Enviadas { get; } = [];

        public Task RecuperarSenalAsync(Guid eventoId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Solo el despachador recupera señales.");

        public Task SenalarDocumentoSubidoAsync(Guid documentoId, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(documentoId);
            return Task.CompletedTask;
        }

        public Task SenalarPerfilTrabajadorCambiadoAsync(Guid trabajadorId, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(trabajadorId);
            return Task.CompletedTask;
        }
    }
}
