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
        perfil.VigenteDesde.Should().Be(Hoy, "la primera declaración vale desde hoy");
        perfil.CodigoPuesto.Should().Be("montador");
        perfil.CodigosActividades.Should().Equal("soldadura");
        perfil.CodigosRiesgos.Should().Equal("polvo");
        perfil.CodigoConvenio.Should().Be("01234567890123");

        var cambio = await handler.Handle(solicitud with { CodigoPuesto = "soldador", Version = perfil.Version }, CancellationToken.None);
        cambio.EsExitoso.Should().BeTrue();
        var manana = _repositorio.Perfil!;
        cambio.Valor.Should().Be(manana.Id).And.NotBe(alta.Valor);
        manana.VigenteDesde.Should().Be(Hoy.AddDays(1), "P-6: un cambio vale desde mañana");
        manana.CodigoPuesto.Should().Be("soldador");
        perfil.CodigoPuesto.Should().Be("montador", "D-1: la versión vigente hoy no cambia");
        _repositorio.Altas.Should().Be(2);
        _guardado.VecesGuardado.Should().Be(2);
    }

    [Fact]
    public async Task Dos_cambios_el_mismo_dia_sustituyen_la_version_de_manana_y_al_dia_siguiente_se_abre_otra()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        var handler = Handler(Usuario(PapelActivo.TenantDeOrigen), new());
        (await handler.Handle(Solicitud(), CancellationToken.None)).EsExitoso.Should().BeTrue();
        var hoy = _repositorio.Perfil!;
        (await handler.Handle(Solicitud() with { CodigoPuesto = "soldador", Version = hoy.Version }, CancellationToken.None))
            .EsExitoso.Should().BeTrue();
        var manana = _repositorio.Perfil!;

        // Mata: dar de alta otra versión de mañana o comparar la Version con la de hoy en vez de con la última.
        var segundo = await handler.Handle(Solicitud() with { CodigoPuesto = "electricista", Version = manana.Version }, CancellationToken.None);

        segundo.Valor.Should().Be(manana.Id);
        _repositorio.Altas.Should().Be(2);
        manana.CodigoPuesto.Should().Be("electricista");
        hoy.CodigoPuesto.Should().Be("montador");
        (await handler.Handle(Solicitud() with { CodigoPuesto = "gruista", Version = hoy.Version }, CancellationToken.None))
            .Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto, "quien edita ve la última versión, la de mañana");

        _reloj.Ahora = _reloj.Ahora.AddDays(1);
        (await handler.Handle(Solicitud() with { CodigoPuesto = "gruista", Version = manana.Version }, CancellationToken.None))
            .EsExitoso.Should().BeTrue();
        _repositorio.Perfil!.VigenteDesde.Should().Be(Hoy.AddDays(2));
        manana.CodigoPuesto.Should().Be("electricista", "ese día ya es el de hoy y no cambia");
        _repositorio.Altas.Should().Be(3);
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

    [Fact]
    public async Task Traduce_el_23505_del_alta_de_la_version_de_manana_a_conflicto()
    {
        // Dos cambios a la vez sobre la versión de hoy dan de alta la misma versión de mañana: la clave única para a uno.
        _repositorio.TrabajadorDelTenant = _trabajador;
        var handler = Handler(Usuario(PapelActivo.TenantDeOrigen), new());
        (await handler.Handle(Solicitud(), CancellationToken.None)).EsExitoso.Should().BeTrue();
        _guardado.ExcepcionAlGuardar = new DbUpdateException("Duplicado", new ExcepcionPostgresFalsa("23505"));

        var resultado = await handler.Handle(
            Solicitud() with { CodigoPuesto = "soldador", Version = _repositorio.Perfil!.Version }, CancellationToken.None);

        resultado.Error.Should().Be(DeclararPerfilTrabajadorErrores.Conflicto);
        _guardado.TokensDeGuardado.Should().HaveCount(2, "control: el alta de mañana llegó a intentar guardarse");
    }

    [Fact]
    public async Task El_23514_solo_es_conflicto_al_sustituir_la_version_de_manana()
    {
        // A medianoche la versión de mañana ya ha empezado para la base y el disparador de D-1 la protege. En un alta, un
        // 23514 es otra cosa (CHECK del convenio o Trabajador anonimizado) y no se disfraza de conflicto.
        _repositorio.TrabajadorDelTenant = _trabajador;
        var handler = Handler(Usuario(PapelActivo.TenantDeOrigen), new());
        _guardado.ExcepcionAlGuardar = new DbUpdateException("CHECK", new ExcepcionPostgresFalsa("23514"));
        await FluentActions.Awaiting(() => handler.Handle(Solicitud(), CancellationToken.None)).Should().ThrowAsync<DbUpdateException>();

        _guardado.ExcepcionAlGuardar = null;
        _repositorio.Vaciar();
        (await handler.Handle(Solicitud(), CancellationToken.None)).EsExitoso.Should().BeTrue();
        (await handler.Handle(Solicitud() with { CodigoPuesto = "soldador", Version = _repositorio.Perfil!.Version }, CancellationToken.None))
            .EsExitoso.Should().BeTrue();
        _guardado.ExcepcionAlGuardar = new DbUpdateException("CHECK", new ExcepcionPostgresFalsa("23514"));

        var sustitucion = await handler.Handle(
            Solicitud() with { CodigoPuesto = "electricista", Version = _repositorio.Perfil!.Version }, CancellationToken.None);

        sustitucion.Error.Should().Be(DeclararPerfilTrabajadorErrores.Conflicto);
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

    [Fact]
    public async Task Emite_la_senal_del_perfil_despues_de_guardar_el_alta_y_cada_actualizacion()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        _guardado.AlGuardar = () => _senalizador.Senalados.Should().BeEmpty("la señal sale después de guardar, nunca antes");
        var handler = Handler(Usuario(PapelActivo.TenantDeOrigen), new());

        (await handler.Handle(Solicitud(), CancellationToken.None)).EsExitoso.Should().BeTrue();
        _senalizador.Senalados.Should().Equal([_trabajador], "IN-43b: el alta avisa con el id del Trabajador");

        _guardado.AlGuardar = () => _senalizador.Senalados.Should().HaveCount(1, "la de la actualización, después de guardarla");
        var cambio = Solicitud() with { CodigoPuesto = "soldador", Version = _repositorio.Perfil!.Version };
        (await handler.Handle(cambio, CancellationToken.None)).EsExitoso.Should().BeTrue();

        _senalizador.Senalados.Should().Equal([_trabajador, _trabajador]);
        _senalizador.DocumentosSenalados.Should().BeEmpty("declarar el perfil no señala Documentos");
        _senalizador.Tokens.Should().OnlyContain(t => t == CancellationToken.None,
            "con el perfil guardado, cancelar la petición no debe perder la señal");
    }

    [Fact]
    public async Task Sin_guardar_no_hay_senal()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        var handler = Handler(Usuario(PapelActivo.TenantDeOrigen), new());

        // Rechazos antes de guardar: riesgo fuera del catálogo, alta con versión, Trabajador de otro Tenant y sin capacidad.
        (await handler.Handle(Solicitud() with { CodigosRiesgos = ["riesgo-retirado"] }, CancellationToken.None)).EsFallido.Should().BeTrue();
        (await handler.Handle(Solicitud() with { Version = Guid.NewGuid() }, CancellationToken.None)).EsFallido.Should().BeTrue();
        (await handler.Handle(Solicitud() with { TrabajadorId = Guid.NewGuid() }, CancellationToken.None)).EsFallido.Should().BeTrue();
        (await Handler(Usuario(PapelActivo.TenantDeOrigen, "GestorCae"), new()).Handle(Solicitud(), CancellationToken.None))
            .EsFallido.Should().BeTrue();

        // Y un alta cuyo guardado choca con otra (23505), que se responde como conflicto.
        _guardado.ExcepcionAlGuardar = new DbUpdateException("Duplicado", new ExcepcionPostgresFalsa("23505"));
        (await handler.Handle(Solicitud(), CancellationToken.None)).Error.Should().Be(DeclararPerfilTrabajadorErrores.Conflicto);
        _guardado.TokensDeGuardado.Should().ContainSingle("control: el alta llegó a intentar guardarse");

        _senalizador.Senalados.Should().BeEmpty("solo se avisa de un perfil guardado");
    }

    [Fact]
    public async Task Un_fallo_inesperado_al_guardar_se_propaga_sin_senal()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        _guardado.ExcepcionAlGuardar = new DbUpdateException("Otro fallo");

        await FluentActions.Awaiting(() => Handler(Usuario(PapelActivo.TenantDeOrigen), new()).Handle(Solicitud(), CancellationToken.None))
            .Should().ThrowAsync<DbUpdateException>();

        _senalizador.Senalados.Should().BeEmpty("el perfil no se guardó");
    }

    [Fact]
    public async Task Si_la_senal_falla_el_perfil_queda_guardado_y_se_responde_exito()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        _senalizador.Falla = true;

        var resultado = await Handler(Usuario(PapelActivo.TenantDeOrigen), new()).Handle(Solicitud(), CancellationToken.None);

        // Mata: dejar que la excepción de la señal salga del handler (el perfil guardado parecería no guardado).
        _senalizador.Senalados.Should().ContainSingle("control: la señal se intentó");
        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(_repositorio.Perfil!.Id);
        _guardado.VecesGuardado.Should().Be(1);
    }

    private readonly SenalizadorFalso _senalizador = new();

    /// <summary>Anota las señales de perfil pedidas; con <see cref="Falla"/>, lanza como lo haría la función sin contexto firmado.</summary>
    private sealed class SenalizadorFalso : CaeManager.Application.Inbound.Senales.ISenalizadorInbound
    {
        public bool Falla { get; set; }

        public List<Guid> Senalados { get; } = [];

        public List<CancellationToken> Tokens { get; } = [];

        // Anota en vez de lanzar: el handler se traga las excepciones de la señal, así que lanzar no se vería.
        public List<Guid> DocumentosSenalados { get; } = [];

        public Task SenalarDocumentoSubidoAsync(Guid documentoId, CancellationToken cancellationToken = default)
        {
            DocumentosSenalados.Add(documentoId);
            return Task.CompletedTask;
        }

        public Task SenalarPerfilTrabajadorCambiadoAsync(Guid trabajadorId, CancellationToken cancellationToken = default)
        {
            Senalados.Add(trabajadorId);
            Tokens.Add(cancellationToken);
            return Falla ? throw new InvalidOperationException("Sin contexto firmado.") : Task.CompletedTask;
        }
    }

    private DeclararPerfilTrabajadorCommand Solicitud() => new(_trabajador, "montador", ["soldadura"], ["polvo"], "01234567890123");

    private UsuarioFalso Usuario(PapelActivo papel, string rol = "Administrador") =>
        new(papel == PapelActivo.Outbound ? Guid.NewGuid() : _tenantTec, papel, rol);

    private DeclararPerfilTrabajadorCommandHandler Handler(
        UsuarioFalso usuario, AlcanceDatosServiceFalso cartera, IAutorizacionInbound? autorizacion = null) =>
        new(autorizacion ?? new AutorizacionInbound(usuario), usuario, cartera, _repositorio, _guardado, _senalizador, _reloj,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DeclararPerfilTrabajadorCommandHandler>.Instance);

    // Mediodía en Madrid del día de negocio Hoy, lejos de la medianoche.
    private static readonly DateOnly Hoy = new(2026, 12, 8);
    private readonly RelojMovil _reloj = new();

    private sealed class RelojMovil : TimeProvider
    {
        public DateTimeOffset Ahora { get; set; } = new(2026, 12, 8, 11, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Ahora;
    }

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

        // Como la base: la de inicio más reciente. Perfil es la última dada de alta, que siempre es esa.
        public Task<PerfilTrabajador?> ObtenerUltimaAsync(Guid trabajadorId, CancellationToken cancellationToken) =>
            Task.FromResult(Perfil);

        public void Vaciar() => Perfil = null;

        public void Agregar(PerfilTrabajador perfil)
        {
            Perfil = perfil;
            Altas++;
        }
    }
}
