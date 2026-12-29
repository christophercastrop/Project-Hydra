using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Tests.Common;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary><see cref="CerrarVeredictoInboundCommand"/>, con los dobles de <see cref="EvidenciasInboundTests"/>.</summary>
public partial class EvidenciasInboundTests
{
    private CerrarVeredictoInboundCommandHandler Cerrar(Guid? usuario = null, Guid? clienteVisible = null, ActorAuditoria? actor = null,
        IRequestHandler<RegistrarEvidenciaInboundCommand, Result<Guid>>? registrar = null, AlcanceMemoizadoFalso? alcance = null,
        string rol = "GestorCae") =>
        new(new AutorizacionInboundQuePermite(), _contratos, (IAlcanceDatosService?)alcance ?? Alcance(clienteVisible ?? _cliente),
            (IInvalidadorAlcance?)alcance ?? new InvalidadorAlcanceInerte(), new UsuarioFijo(usuario ?? _gestor, rol), new ActorFijo(actor ?? SinImpersonacion),
            new VeredictosQueryContextFalso(_veredictos.Lista), _veredictos,
            registrar ?? Registrar(clienteVisible: clienteVisible, usuario: Gestor(usuario), actor: actor, reloj: new RelojFijo(Ahora)), _lector, _unidad,
            _descarte, new RelojFijo(Ahora), NullLogger<CerrarVeredictoInboundCommandHandler>.Instance);

    [Fact]
    public async Task Cerrar_un_veredicto_que_ya_se_puede_aplicar_lo_aplica()
    {
        var veredicto = VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera);

        var resultado = await Cerrar().Handle(new(veredicto.Id), CancellationToken.None);

        resultado.Valor.Should().Be(CierreVeredictoInbound.Aplicado);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
    }

    [Theory]
    [MemberData(nameof(FallosDelArchivo))]
    public async Task Otro_Gestor_CAE_cierra_un_veredicto_cuyo_archivo_no_se_puede_leer(Exception fallo)
    {
        var veredicto = VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera);

        var resultado = await Cerrar(usuario: Guid.NewGuid(), registrar: RegistrarCon(new OriginalesConPrimeraApertura(_originales, () => throw fallo)))
            .Handle(new(veredicto.Id), CancellationToken.None);

        resultado.Valor.Should().Be(CierreVeredictoInbound.CerradoSinArchivo);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Descartado);
        ((IAccionAuditoriaPropia)veredicto).ConsumirAccionAuditoria().Should().Be(RegistroAuditoria.AccionDecisionCerradaSinArchivo);
        _repositorio.Agregadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_autorizacion_vigente_el_veredicto_se_puede_cerrar_a_mano()
    {
        var veredicto = VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera);
        _lector.Autorizacion = _lector.Autorizacion! with { VigenteHoy = false };
        _lector.Documentos.Clear();

        (await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None)).Valor.Should().Be(0);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana, "solo no se cierra: la autorización puede volver");

        (await Cerrar().Handle(new(veredicto.Id), CancellationToken.None)).Valor.Should().Be(CierreVeredictoInbound.CerradoSinAutorizacion);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Descartado);
        ((IAccionAuditoriaPropia)veredicto).ConsumirAccionAuditoria().Should().Be(RegistroAuditoria.AccionDecisionCerradaSinLectura);
    }

    [Fact]
    public async Task Un_veredicto_que_ya_no_podra_aplicarse_se_cierra()
    {
        var veredicto = VeredictoVencidoHace(TimeSpan.FromDays(2));
        FaltaDesdeHace(veredicto, RegistrarEvidenciaInboundCommandHandler.PlazoSinOriginal);
        SinSuDocumento(veredicto);

        (await Cerrar().Handle(new(veredicto.Id), CancellationToken.None)).Valor.Should().Be(CierreVeredictoInbound.Cerrado);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Descartado);
        ((IAccionAuditoriaPropia)veredicto).ConsumirAccionAuditoria().Should().Be(RegistroAuditoria.AccionDecisionCerrada);
    }

    [Fact]
    public async Task Si_otra_via_lo_resuelve_mientras_se_cierra_responde_como_si_no_existiera()
    {
        var veredicto = VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera);
        _lector.Autorizacion = _lector.Autorizacion! with { VigenteHoy = false };
        _lector.Documentos.Clear();
        _unidad.ExcepcionAlGuardar = new DbUpdateException("ya resuelto", new ErrorDeLaBase("23514", "TR_VeredictosInbound_Terminal"));

        var resultado = await Cerrar().Handle(new(veredicto.Id), CancellationToken.None);

        resultado.Error.Should().Be(VeredictoInboundErrores.NoEncontrado);
        _descarte.Veces.Should().Be(1);
    }

    [Fact]
    public async Task Un_original_que_no_se_lista_desde_hace_poco_no_se_cierra_a_mano()
    {
        var veredicto = VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera);
        SinSuDocumento(veredicto);

        var resultado = await Cerrar().Handle(new(veredicto.Id), CancellationToken.None);

        resultado.Error.Should().Be(VeredictoInboundErrores.NoSePuedeCerrar);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Quien_subio_la_version_no_cierra_el_veredicto_sea_suyo_o_de_otro(bool suyo)
    {
        var veredicto = VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera);
        MarcarSubidoPorQuienLee();

        var resultado = await Cerrar(usuario: suyo ? null : Guid.NewGuid()).Handle(new(veredicto.Id), CancellationToken.None);

        resultado.Error.Should().Be(VeredictoInboundErrores.SubidoPorQuienCierra);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Quien_subio_la_version_no_cierra_un_rechazo_cuyo_archivo_no_se_puede_leer(bool loSubio)
    {
        var veredicto = VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera, Ilegible);
        if (loSubio)
            MarcarSubidoPorQuienLee();

        var resultado = await Cerrar(usuario: Guid.NewGuid(),
                registrar: RegistrarCon(new OriginalesConPrimeraApertura(_originales, () => throw new IOException("lectura interrumpida"))))
            .Handle(new(veredicto.Id), CancellationToken.None);

        resultado.EsExitoso.Should().Be(!loSubio);
        if (loSubio)
            resultado.Error.Should().Be(VeredictoInboundErrores.SubidoPorQuienCierra);
        veredicto.Estado.Should().Be(loSubio ? EstadoVeredictoInbound.EnVentana : EstadoVeredictoInbound.Descartado);
    }

    [Theory]
    [InlineData(false, true, "GestorCae", true)]
    [InlineData(false, false, "GestorCae", false)]
    [InlineData(false, false, "CoordinadorCae", false)]
    [InlineData(false, false, "Administrador", true)]
    [InlineData(true, true, "GestorCae", false)]
    [InlineData(true, false, "GestorCae", false)]
    [InlineData(true, false, "Administrador", true)]
    public async Task Sin_autorizacion_vigente_solo_cierra_quien_lo_valido_o_un_Administrador(bool rechazo, bool suyo, string rol, bool cierra)
    {
        var veredicto = VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera, rechazo ? Ilegible : null);
        _lector.Autorizacion = _lector.Autorizacion! with { VigenteHoy = false };
        _lector.Documentos.Clear();

        var resultado = await Cerrar(usuario: suyo ? null : Guid.NewGuid(), rol: rol).Handle(new(veredicto.Id), CancellationToken.None);

        resultado.EsExitoso.Should().Be(cierra);
        if (cierra)
            resultado.Valor.Should().Be(CierreVeredictoInbound.CerradoSinAutorizacion);
        else
            resultado.Error.Should().Be(VeredictoInboundErrores.CierraQuienValidoOAdministrador);
        veredicto.Estado.Should().Be(cierra ? EstadoVeredictoInbound.Descartado : EstadoVeredictoInbound.EnVentana);
    }

    [Fact]
    public async Task Si_la_autorizacion_acaba_mientras_se_cierra_otro_Gestor_CAE_ya_no_lo_cierra()
    {
        var veredicto = VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera);
        var sinArchivo = RegistrarCon(new OriginalesConPrimeraApertura(_originales, () =>
        {
            _lector.Autorizacion = _lector.Autorizacion! with { VigenteHoy = false };
            _lector.Documentos.Clear();
            throw new IOException("lectura interrumpida");
        }));

        var resultado = await Cerrar(usuario: Guid.NewGuid(), registrar: sinArchivo).Handle(new(veredicto.Id), CancellationToken.None);

        resultado.Error.Should().Be(VeredictoInboundErrores.CierraQuienValidoOAdministrador);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
    }

    private static readonly RechazoInicialEvidenciaInbound Ilegible = new(CausaRechazoEvidenciaInbound.Ilegible, "No se lee.");

    [Fact]
    public async Task Si_pierde_la_cartera_mientras_se_intenta_aplicar_no_lo_cierra()
    {
        var veredicto = VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera);
        var alcance = new AlcanceMemoizadoFalso(Alcance(_cliente));

        var resultado = await Cerrar(alcance: alcance, registrar: new RegistroSinAutorizacion(alcance.Revocar))
            .Handle(new(veredicto.Id), CancellationToken.None);

        resultado.Error.Should().Be(VeredictoInboundErrores.NoEncontrado);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        _orden.Should().NotContain("SaveChanges");
        _lector.Llamadas.Should().BeEmpty("sin la cartera no se vuelve a leer el otro Tenant");
    }

    [Fact]
    public async Task Si_pierde_la_cartera_despues_de_comprobar_quien_subio_la_version_no_lo_cierra()
    {
        var veredicto = VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera);
        var alcance = new AlcanceMemoizadoFalso(Alcance(_cliente));
        _lector.DespuesDeListar = alcance.Revocar;

        var resultado = await Cerrar(alcance: alcance, registrar: new RegistroSinArchivo()).Handle(new(veredicto.Id), CancellationToken.None);

        _lector.Llamadas.Should().NotBeEmpty("la cartera se pierde después de listar");
        resultado.Error.Should().Be(VeredictoInboundErrores.NoEncontrado);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        _orden.Should().NotContain("SaveChanges");
    }

    [Fact]
    public async Task Si_el_Documento_no_se_lista_con_la_autorizacion_vigente_no_se_cierra_sin_saber_quien_lo_subio()
    {
        var veredicto = VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera);
        _lector.Documentos.Clear();

        var resultado = await Cerrar(registrar: new RegistroSinArchivo()).Handle(new(veredicto.Id), CancellationToken.None);

        resultado.Error.Should().Be(VeredictoInboundErrores.NoSePuedeCerrar);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_la_autorizacion_vuelve_mientras_se_cierra_la_decision_sigue_pendiente(bool seLista)
    {
        var veredicto = VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera);
        if (!seLista)
            _lector.Documentos.Clear();
        var desde = Ahora.UtcDateTime.AddMinutes(-30);
        veredicto.AnotarOriginalAusente(desde);

        var resultado = await Cerrar(registrar: new RegistroSinAutorizacion(() => { })).Handle(new(veredicto.Id), CancellationToken.None);

        resultado.Error.Should().Be(VeredictoInboundErrores.NoSePuedeCerrar);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana, "ya se puede aplicar");
        veredicto.OriginalFaltaDesdeUtc.Should().Be(seLista ? null : desde, "quien lo ve listado olvida la ausencia anterior");
    }

    [Fact]
    public async Task Un_original_que_reaparece_despues_de_darlo_por_retirado_no_cierra_la_decision()
    {
        var veredicto = VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera);

        var resultado = await Cerrar(registrar: new RegistroConOriginalRetirado()).Handle(new(veredicto.Id), CancellationToken.None);

        resultado.Error.Should().Be(VeredictoInboundErrores.NoSePuedeCerrar);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
    }

    [Fact]
    public async Task Si_la_marca_de_ausencia_cambia_mientras_se_cierra_no_se_cierra()
    {
        var veredicto = VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera);
        _unidad.ExcepcionAlGuardar = new ConflictoDeConcurrencia(veredicto);

        var resultado = await Cerrar(registrar: new RegistroSinArchivo()).Handle(new(veredicto.Id), CancellationToken.None);

        resultado.Error.Should().Be(VeredictoInboundErrores.NoSePuedeCerrar);
        _descarte.Veces.Should().Be(2, "uno por el intento de aplicar y otro por el cierre rechazado");
    }

    [Fact]
    public async Task El_conflicto_de_otra_fila_al_cerrar_no_se_calla()
    {
        var veredicto = VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera);
        var otro = VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera);
        _veredictos.Lista.Remove(otro);
        otro.Id.Should().NotBe(veredicto.Id);
        _unidad.ExcepcionAlGuardar = new ConflictoDeConcurrencia(otro);

        var cerrar = () => Cerrar(registrar: new RegistroSinArchivo()).Handle(new(veredicto.Id), CancellationToken.None);

        (await cerrar.Should().ThrowAsync<DbUpdateConcurrencyException>()).Which.Should().BeSameAs(_unidad.ExcepcionAlGuardar);
    }

    [Fact]
    public async Task Se_deja_una_hora_a_que_se_aplique_sola()
    {
        CerrarVeredictoInboundCommand.Espera.Should().Be(TimeSpan.FromHours(1));
        var veredicto = VeredictoVencidoHace(TimeSpan.FromMinutes(59));

        (await Cerrar().Handle(new(veredicto.Id), CancellationToken.None)).Error.Should().Be(VeredictoInboundErrores.NoEncontrado);
    }

    private sealed class RegistroSinArchivo : IRequestHandler<RegistrarEvidenciaInboundCommand, Result<Guid>>
    {
        public Task<Result<Guid>> Handle(RegistrarEvidenciaInboundCommand request, CancellationToken cancellationToken) =>
            throw new IOException("lectura interrumpida");
    }

    private sealed class RegistroConOriginalRetirado : IRequestHandler<RegistrarEvidenciaInboundCommand, Result<Guid>>
    {
        public Task<Result<Guid>> Handle(RegistrarEvidenciaInboundCommand request, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Fallo<Guid>(VeredictoInboundErrores.OriginalRetirado));
    }

    private sealed class RegistroSinAutorizacion(Action alIntentar) : IRequestHandler<RegistrarEvidenciaInboundCommand, Result<Guid>>
    {
        public Task<Result<Guid>> Handle(RegistrarEvidenciaInboundCommand request, CancellationToken cancellationToken)
        {
            alIntentar();
            return Task.FromResult(Result.Fallo<Guid>(VeredictoInboundErrores.AutorizacionNoVigente));
        }
    }

    [Theory]
    [InlineData("no existe")]
    [InlineData("impersonación")]
    [InlineData("fuera de la cartera")]
    [InlineData("vencido hace menos de una hora")]
    [InlineData("ya deshecho")]
    public async Task Lo_que_no_se_puede_cerrar_responde_como_si_no_existiera_y_no_cambia(string caso)
    {
        var veredicto = VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera
            - (caso == "vencido hace menos de una hora" ? TimeSpan.FromSeconds(1) : TimeSpan.Zero));
        if (caso == "ya deshecho")
            veredicto.Deshacer(_gestor, veredicto.RegistradoEnUtc);
        var estado = veredicto.Estado;
        _lector.Autorizacion = _lector.Autorizacion! with { VigenteHoy = false };

        var resultado = await Cerrar(
                clienteVisible: caso == "fuera de la cartera" ? Guid.NewGuid() : null,
                actor: caso == "impersonación" ? ConImpersonacion : null)
            .Handle(new(caso == "no existe" ? Guid.NewGuid() : veredicto.Id), CancellationToken.None);

        resultado.Error.Should().Be(VeredictoInboundErrores.NoEncontrado);
        veredicto.Estado.Should().Be(estado);
        _lector.Llamadas.Should().BeEmpty("no se lee el otro Tenant");
    }

    [Fact]
    public async Task Un_fallo_de_la_base_al_intentar_aplicar_no_cierra_el_veredicto()
    {
        var veredicto = VeredictoVencidoHace(CerrarVeredictoInboundCommand.Espera);
        var fallo = new ErrorDeLaBase("57P01", restriccion: null);

        var cerrar = () => Cerrar(registrar: new RegistroConFallos(new() { [veredicto.Id] = fallo }, Registrar()))
            .Handle(new(veredicto.Id), CancellationToken.None);

        (await cerrar.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(fallo);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
    }
}
