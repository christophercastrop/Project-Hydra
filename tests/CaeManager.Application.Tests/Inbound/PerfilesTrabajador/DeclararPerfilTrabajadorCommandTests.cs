using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.PerfilesTrabajador.Commands.DeclararPerfilTrabajador;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Tests.Inbound.PerfilesTrabajador;

public class DeclararPerfilTrabajadorCommandTests
{
    private readonly Guid _tenantTec = Guid.NewGuid();
    private readonly Guid _trabajador = Guid.NewGuid();
    private readonly Repositorio _repositorio = new();
    private readonly UnitOfWorkFalso _guardado = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Declara_y_actualiza_como_Administrador_del_Tenant_TEC_o_del_Operador_CAE_externo_con_cartera(bool externo)
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        var usuario = Usuario(externo ? PapelActivo.Outbound : PapelActivo.TenantDeOrigen);
        var handler = Handler(usuario, new());
        var solicitud = Solicitud();

        var alta = await handler.Handle(solicitud, CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();
        var perfil = _repositorio.Perfil!;
        alta.Valor.Should().Be(perfil.Id);
        perfil.TrabajadorId.Should().Be(_trabajador);
        perfil.CodigoPuesto.Should().Be("montador");
        perfil.CodigosActividades.Should().Equal("soldadura");
        perfil.CodigosRiesgos.Should().Equal("polvo");
        perfil.CodigoConvenio.Should().Be("01234567890123");

        var cambio = await handler.Handle(solicitud with { CodigoPuesto = "soldador", Version = perfil.Version }, CancellationToken.None);
        cambio.EsExitoso.Should().BeTrue();
        cambio.Valor.Should().Be(alta.Valor);
        perfil.CodigoPuesto.Should().Be("soldador");
        _repositorio.Altas.Should().Be(1);
        _guardado.VecesGuardado.Should().Be(2);
    }

    [Fact]
    public async Task Consulta_la_cartera_del_Administrador_efectivo_aunque_tenga_acceso_total()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        var cartera = new AlcanceCarteraRegistrado();
        var handler = Handler(Usuario(PapelActivo.Outbound), cartera);

        var resultado = await handler.Handle(Solicitud(), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        cartera.ConsultasDeTrabajadores.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_cuenta_sin_rol_efectivo_Administrador_no_declara(bool capacidadConcedida)
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        var handler = Handler(Usuario(PapelActivo.TenantDeOrigen, "GestorCae"), new(),
            capacidadConcedida ? new ParticipanteTecConcedido() : null);

        var resultado = await handler.Handle(Solicitud(), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(capacidadConcedida
            ? "PerfilTrabajador.SoloAdministrador" : AutorizacionInboundErrores.SinCapacidad.Codigo);
        _guardado.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task El_Administrador_no_declara_para_un_Trabajador_de_otro_Tenant_aunque_su_cartera_no_recorte()
    {
        _repositorio.TrabajadorDelTenant = Guid.NewGuid();
        var resultado = await Handler(Usuario(PapelActivo.TenantDeOrigen), new()).Handle(Solicitud(), CancellationToken.None);

        resultado.Error.Should().Be(DeclararPerfilTrabajadorErrores.TrabajadorNoEncontrado);
        _repositorio.Perfil.Should().BeNull();
        _guardado.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Rechaza_un_riesgo_que_no_es_activo_en_el_catalogo_antes_de_guardar()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        var solicitud = Solicitud() with { CodigosRiesgos = ["riesgo-retirado"] };

        var resultado = await Handler(Usuario(PapelActivo.TenantDeOrigen), new()).Handle(solicitud, CancellationToken.None);

        resultado.Error.Should().Be(DeclararPerfilTrabajadorErrores.RiesgoNoActivo);
        _repositorio.Perfil.Should().BeNull();
        _guardado.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Rechaza_la_edicion_con_version_obsoleta_sin_tocar_el_perfil()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        var handler = Handler(Usuario(PapelActivo.TenantDeOrigen), new());
        var solicitud = Solicitud();
        (await handler.Handle(solicitud, CancellationToken.None)).EsExitoso.Should().BeTrue();
        var perfil = _repositorio.Perfil!;

        var resultado = await handler.Handle(
            solicitud with { CodigoPuesto = "soldador", Version = Guid.NewGuid() }, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        perfil.CodigoPuesto.Should().Be("montador");
        _guardado.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Rechaza_el_alta_con_la_version_de_un_perfil_que_ya_no_existe()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;

        var resultado = await Handler(Usuario(PapelActivo.TenantDeOrigen), new())
            .Handle(Solicitud() with { Version = Guid.NewGuid() }, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(DeclararPerfilTrabajadorErrores.Conflicto);
        _repositorio.Altas.Should().Be(0);
        _guardado.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Traduce_el_23505_del_alta_a_conflicto()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        _guardado.ExcepcionAlGuardar = new DbUpdateException("Duplicado", new ExcepcionPostgresFalsa("23505"));

        var resultado = await Handler(Usuario(PapelActivo.TenantDeOrigen), new())
            .Handle(Solicitud(), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(DeclararPerfilTrabajadorErrores.Conflicto);
        _guardado.TokensDeGuardado.Should().ContainSingle();
    }

    [Theory]
    [InlineData(true, nameof(DeclararPerfilTrabajadorCommand.CodigosActividades))]
    [InlineData(false, nameof(DeclararPerfilTrabajadorCommand.CodigosRiesgos))]
    public void El_validador_admite_100_codigos_y_rechaza_101_en_cada_lista(bool actividades, string propiedad)
    {
        var validador = new DeclararPerfilTrabajadorCommandValidator();
        var codigos = Enumerable.Range(1, 101).Select(n => $"codigo-{n}").ToArray();
        var solicitud = Solicitud();
        var limite = actividades
            ? solicitud with { CodigosActividades = codigos[..100] }
            : solicitud with { CodigosRiesgos = codigos[..100] };
        var exceso = actividades
            ? solicitud with { CodigosActividades = codigos }
            : solicitud with { CodigosRiesgos = codigos };

        validador.Validate(limite).IsValid.Should().BeTrue();
        validador.Validate(exceso).Errors.Should().ContainSingle().Which.PropertyName.Should().Be(propiedad);
    }

    [Fact]
    public async Task Entrega_al_guardado_la_entidad_auditable_con_los_codigos_enmascarados()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        _guardado.AlGuardar = () =>
        {
            _repositorio.Perfil.Should().NotBeNull();
            var auditable = _repositorio.Perfil.Should().BeAssignableTo<IPropiedadesSensiblesAuditoria>().Subject;
            auditable.PropiedadesSensiblesAuditoria.Should().BeEquivalentTo(
                ["CodigoPuesto", "CodigoConvenio", "CodigosActividades", "CodigosRiesgos"]);
        };

        var resultado = await Handler(Usuario(PapelActivo.TenantDeOrigen), new()).Handle(Solicitud(), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        _guardado.VecesGuardado.Should().Be(1);
    }

    private DeclararPerfilTrabajadorCommand Solicitud() => new(_trabajador, "montador", ["soldadura"], ["polvo"], "01234567890123");

    private UsuarioFalso Usuario(PapelActivo papel, string rol = "Administrador") =>
        new(papel == PapelActivo.Outbound ? Guid.NewGuid() : _tenantTec, papel, rol);

    private DeclararPerfilTrabajadorCommandHandler Handler(
        UsuarioFalso usuario, AlcanceDatosServiceFalso cartera, IAutorizacionInbound? autorizacion = null) =>
        new(autorizacion ?? new AutorizacionInbound(usuario), usuario, cartera, _repositorio, _guardado);

    private sealed class UsuarioFalso(Guid origen, PapelActivo papel, string rol)
        : CurrentUserServiceFalso(Guid.NewGuid(), rol, origen), ICurrentUserService
    {
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }

    private sealed class ParticipanteTecConcedido : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(capacidad == CapacidadInbound.ParticipanteTec);
    }

    private sealed class AlcanceCarteraRegistrado : AlcanceDatosServiceFalso, IAlcanceDatosService
    {
        public int ConsultasDeTrabajadores { get; private set; }

        Task<IReadOnlyList<Guid>?> IAlcanceDatosService.ObtenerTrabajadorIdsVisiblesAsync(CancellationToken cancellationToken)
        {
            ConsultasDeTrabajadores++;
            return base.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);
        }
    }

    private sealed class ExcepcionPostgresFalsa(string estadoSql) : DbException
    {
        public override string? SqlState { get; } = estadoSql;
    }

    private sealed class Repositorio : IPerfilTrabajadorRepository
    {
        public Guid TrabajadorDelTenant { get; set; }
        public PerfilTrabajador? Perfil { get; private set; }
        public int Altas { get; private set; }

        public Task<bool> ExisteTrabajadorDelTenantAsync(Guid trabajadorId, CancellationToken cancellationToken) =>
            Task.FromResult(trabajadorId == TrabajadorDelTenant);

        public Task<bool> ActividadesActivasAsync(IReadOnlyList<string> codigosActividades, CancellationToken cancellationToken) =>
            Task.FromResult(codigosActividades.All(c => c == "soldadura"));

        public Task<bool> RiesgosActivosAsync(IReadOnlyList<string> codigosRiesgos, CancellationToken cancellationToken) =>
            Task.FromResult(codigosRiesgos.All(c => c == "polvo"));

        public Task<PerfilTrabajador?> ObtenerAsync(Guid trabajadorId, CancellationToken cancellationToken) =>
            Task.FromResult(Perfil);

        public void Agregar(PerfilTrabajador perfil)
        {
            Perfil = perfil;
            Altas++;
        }
    }
}
