using CaeManager.Application.Common;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Application.Inbound.CredencialesAcceso.Commands.RotarClaveFirmaCredenciales;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tests.Plataforma;
using CaeManager.Application.Tests.Plataforma.ConcederPrivilegio;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plataforma;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.CredencialesAcceso;

/// <summary>
/// O0-2: la barrera de Application de la rotación de la clave de firma de credenciales (concesión AdminPlataforma global,
/// fuera de una Sesión Privilegiada, segundo factor activo y superado en la sesión, motivo) y el orden auditoría → rotación.
/// Que la base repita la autorización y que la fila lleve la identidad efectiva lo prueba la integración bajo runtime
/// (<c>RotarClaveFirmaCredencialesBajoRuntimeTests</c>).
/// </summary>
public class RotarClaveFirmaCredencialesCommandTests
{
    private static readonly Guid Actor = Guid.NewGuid();
    private static readonly DateTimeOffset Ahora = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);

    public enum Barrera
    {
        SinUsuario,
        ConcesionAcotada,
        SinConcesion,
        EnSesionPrivilegiada,
        SinDobleFactor,
        SinTotpEnSesion,
    }

    [Theory]
    [InlineData(Barrera.SinUsuario, false)]
    [InlineData(Barrera.ConcesionAcotada, false)]
    [InlineData(Barrera.SinConcesion, false)]
    [InlineData(Barrera.EnSesionPrivilegiada, false)]
    [InlineData(Barrera.SinDobleFactor, false)]
    [InlineData(Barrera.SinTotpEnSesion, false)]
    [InlineData(Barrera.ConcesionAcotada, true)]
    [InlineData(Barrera.SinDobleFactor, true)]
    [InlineData(Barrera.SinTotpEnSesion, true)]
    public async Task Sin_la_autoridad_completa_no_se_rota_nada_ni_se_escribe_nada(Barrera barrera, bool emergencia)
    {
        var (usuario, sesion, autorizacion, esperado) = Escenario(barrera);
        var e = new Entorno();

        var resultado = await e.Handler(usuario, sesion, autorizacion)
            .Handle(new RotarClaveFirmaCredencialesCommand(emergencia, "Rotación anual"), default);

        resultado.Error.Should().Be(esperado);
        e.Eventos.Should().BeEmpty("ni se guarda la auditoría ni se toca el llavero");
        e.Writer.RegistrosAnadidos.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\n")]
    public async Task Sin_motivo_no_se_rota_nada_ni_se_escribe_nada(string? motivo)
    {
        var e = new Entorno();

        var resultado = await e.Handler().Handle(new RotarClaveFirmaCredencialesCommand(false, motivo!), default);

        resultado.Error.Should().Be(ErroresRotacionClaveFirma.MotivoObligatorio);
        e.Eventos.Should().BeEmpty();
        new RotarClaveFirmaCredencialesCommandValidator()
            .Validate(new RotarClaveFirmaCredencialesCommand(false, motivo!)).IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task Un_motivo_demasiado_largo_tampoco_rota()
    {
        var e = new Entorno();
        var largo = new string('x', RegistroAuditoriaPlataforma.LongitudMaximaMotivo + 1);

        var resultado = await e.Handler().Handle(new RotarClaveFirmaCredencialesCommand(true, largo), default);

        resultado.Error.Should().Be(ErroresRotacionClaveFirma.MotivoObligatorio);
        e.Eventos.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, AccionAuditoriaPlataforma.RotacionClaveFirmaCredenciales, "rotar")]
    [InlineData(true, AccionAuditoriaPlataforma.RotacionEmergenciaClaveFirmaCredenciales, "rotar-emergencia")]
    public async Task Con_la_autoridad_completa_se_audita_primero_y_despues_se_rota_con_el_kid_auditado(
        bool emergencia, AccionAuditoriaPlataforma accion, string rotacion)
    {
        var e = new Entorno();

        var resultado = await e.Handler().Handle(new RotarClaveFirmaCredencialesCommand(emergencia, "  Clave expuesta en un registro  "), default);

        resultado.EsExitoso.Should().BeTrue();
        e.Eventos.Should().Equal("guardar", $"{rotacion}:{Entorno.KidNuevo}", "confirmar");
        var registro = e.Writer.RegistrosAnadidos.Should().ContainSingle().Subject;
        registro.ActorUsuarioId.Should().Be(Actor, "el rastro lleva al Actor real");
        registro.Accion.Should().Be(accion);
        registro.Motivo.Should().Be("Clave expuesta en un registro");
        registro.SegundoFactorVerificado.Should().BeTrue();
        registro.TenantObjetivoId.Should().BeNull("la clave es de toda la plataforma");
        registro.FechaUtc.Should().Be(Ahora.UtcDateTime);
        registro.Detalle.Should().Contain($"kid nuevo {Entorno.KidNuevo}").And.Contain($"{Entorno.KidActivo} (activa)");
    }

    [Fact]
    public async Task Si_la_base_rechaza_la_auditoria_no_se_rota()
    {
        var e = new Entorno { GuardarFalla = true };

        var accion = () => e.Handler().Handle(new RotarClaveFirmaCredencialesCommand(true, "Clave comprometida"), default);

        await accion.Should().ThrowAsync<InvalidOperationException>().WithMessage("42501*");
        e.Eventos.Should().Equal("guardar", "deshacer");
    }

    [Fact]
    public async Task Si_el_llavero_no_se_puede_rotar_se_deshace_la_auditoria()
    {
        var e = new Entorno { RotarFalla = true };

        var resultado = await e.Handler().Handle(new RotarClaveFirmaCredencialesCommand(false, "Rotación anual"), default);

        resultado.Error.Should().Be(ErroresRotacionClaveFirma.LlaveroIlegible);
        e.Eventos.Should().Equal("guardar", "deshacer");
    }

    [Fact]
    public async Task Con_el_llavero_ilegible_la_emergencia_sigue_y_lo_dice_en_el_detalle()
    {
        var e = new Entorno { LecturaFalla = true };

        var resultado = await e.Handler().Handle(new RotarClaveFirmaCredencialesCommand(true, "Clave comprometida"), default);

        resultado.EsExitoso.Should().BeTrue();
        e.Writer.RegistrosAnadidos.Single().Detalle.Should().Contain("llavero ilegible");
        e.Eventos.Should().Equal("guardar", $"rotar-emergencia:{Entorno.KidNuevo}", "confirmar");
    }

    // ── Dobles ────────────────────────────────────────────────────────────────

    private static (ICurrentUserService, ISesionPrivilegiadaActual, IAutorizacionAdminPlataforma, Error) Escenario(Barrera barrera) =>
        barrera switch
        {
            Barrera.SinUsuario => (new CurrentUserServiceFalso(null, tieneDobleFactorActivo: true, superoTotp: true),
                new SesionFalsa(null), AutorizacionAdminPlataformaFalsa.Global(), ErroresRotacionClaveFirma.SinUsuario),
            Barrera.ConcesionAcotada => (UsuarioCompleto(), new SesionFalsa(null),
                AutorizacionAdminPlataformaFalsa.AcotadaA(Guid.NewGuid()), ErroresRotacionClaveFirma.SoloActorDePlataforma),
            Barrera.SinConcesion => (UsuarioCompleto(), new SesionFalsa(null),
                AutorizacionAdminPlataformaFalsa.SinNada(), ErroresRotacionClaveFirma.SoloActorDePlataforma),
            Barrera.EnSesionPrivilegiada => (UsuarioCompleto(),
                new SesionFalsa(new SesionPrivilegiadaActiva(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), CapacidadPrivilegio.AdminPlataforma, null)),
                AutorizacionAdminPlataformaFalsa.Global(), ErroresRotacionClaveFirma.SoloActorDePlataforma),
            Barrera.SinDobleFactor => (new CurrentUserServiceFalso(Actor, tieneDobleFactorActivo: false, superoTotp: true),
                new SesionFalsa(null), AutorizacionAdminPlataformaFalsa.Global(), ErroresRotacionClaveFirma.SinDobleFactor),
            Barrera.SinTotpEnSesion => (new CurrentUserServiceFalso(Actor, tieneDobleFactorActivo: true, superoTotp: false),
                new SesionFalsa(null), AutorizacionAdminPlataformaFalsa.Global(), ErroresRotacionClaveFirma.TotpNoVerificado),
            _ => throw new ArgumentOutOfRangeException(nameof(barrera)),
        };

    private static CurrentUserServiceFalso UsuarioCompleto() => new(Actor, tieneDobleFactorActivo: true, superoTotp: true);

    private sealed class Entorno
    {
        public const string KidNuevo = "00112233aabbccdd";
        public const string KidActivo = "ffeeddcc00000001";

        public List<string> Eventos { get; } = [];
        public PlataformaWriterFalso Writer { get; } = new();
        public bool GuardarFalla { get; init; }
        public bool RotarFalla { get; init; }
        public bool LecturaFalla { get; init; }

        public RotarClaveFirmaCredencialesCommandHandler Handler(
            ICurrentUserService? usuario = null, ISesionPrivilegiadaActual? sesion = null, IAutorizacionAdminPlataforma? autorizacion = null)
        {
            var llavero = new LlaveroFalso(this);
            return new RotarClaveFirmaCredencialesCommandHandler(
                usuario ?? UsuarioCompleto(), sesion ?? new SesionFalsa(null), autorizacion ?? AutorizacionAdminPlataformaFalsa.Global(),
                llavero, llavero, Writer, new UnidadFalsa(this), new TransaccionFalsa(this), new RelojFijo(Ahora));
        }
    }

    private sealed class LlaveroFalso(Entorno e) : IAdministradorLlaveroCredencialAcceso, IFirmanteCredencialAcceso
    {
        public string NuevoKid() => Entorno.KidNuevo;

        public void Rotar(string? kidNuevo = null) => Anotar("rotar", kidNuevo);

        public void RotarDeEmergencia(string? kidNuevo = null) => Anotar("rotar-emergencia", kidNuevo);

        private void Anotar(string que, string? kid)
        {
            if (e.RotarFalla)
                throw new InvalidOperationException("El llavero de credenciales de acceso no se puede leer.");
            e.Eventos.Add($"{que}:{kid}");
        }

        public IReadOnlyList<ClavePublicaCredencial> ClavesPublicasVigentes() => e.LecturaFalla
            ? throw new InvalidOperationException("El llavero de credenciales de acceso no se puede leer.")
            : [new ClavePublicaCredencial(Entorno.KidActivo, "spki", true), new ClavePublicaCredencial("ffeeddcc00000000", "spki", false)];

        public IReadOnlyList<string> Firmar(CredencialParaFirmar credencial) => throw new NotSupportedException();

        public CredencialVerificada? Verificar(string? token) => throw new NotSupportedException();
    }

    private sealed class UnidadFalsa(Entorno e) : IUnitOfWork
    {
        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            e.Eventos.Add("guardar");
            // Lo que haría la RLS de RegistrosAuditoriaPlataforma si la concesión se revocó entre la comprobación y el alta.
            return e.GuardarFalla
                ? throw new InvalidOperationException("42501: new row violates row-level security policy")
                : Task.FromResult(1);
        }
    }

    private sealed class TransaccionFalsa(Entorno e) : ITransaccionDeComando
    {
        public async Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            Result resultado;
            try
            {
                resultado = await operacion(cancellationToken);
            }
            catch
            {
                e.Eventos.Add("deshacer");
                throw;
            }

            e.Eventos.Add(resultado.EsExitoso ? "confirmar" : "deshacer");
            return resultado;
        }
    }

    private sealed class SesionFalsa(SesionPrivilegiadaActiva? sesion) : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) => Task.FromResult(sesion);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) => Task.FromResult(sesion);
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }
}

/// <summary>La regla de conservación del llavero (DECISION_LOG 2026-11-25): 30 días después de la última fecha máxima, ese día incluido.</summary>
public class ConservacionClaveFirmaCredencialTests
{
    private static readonly DateOnly Maxima = new(2026, 12, 31);

    [Fact]
    public void Verifica_hasta_30_dias_despues_de_la_ultima_fecha_maxima_ese_dia_incluido()
    {
        ConservacionClaveFirmaCredencial.VerificaHasta(Maxima).Should().Be(new DateOnly(2027, 1, 30));
        ConservacionClaveFirmaCredencial.SigueVerificando(Maxima, new DateOnly(2026, 12, 1)).Should().BeTrue();
        ConservacionClaveFirmaCredencial.SigueVerificando(Maxima, Maxima).Should().BeTrue();
        ConservacionClaveFirmaCredencial.SigueVerificando(Maxima, new DateOnly(2027, 1, 30)).Should().BeTrue();
        ConservacionClaveFirmaCredencial.SigueVerificando(Maxima, new DateOnly(2027, 1, 31)).Should().BeFalse();
    }

    [Fact]
    public void Una_clave_que_nunca_firmo_no_verifica()
    {
        ConservacionClaveFirmaCredencial.VerificaHasta(null).Should().BeNull();
        ConservacionClaveFirmaCredencial.SigueVerificando(null, new DateOnly(2026, 1, 1)).Should().BeFalse();
    }
}
