using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.ContinuarSinAutorizarLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerPrimerAccesoTec;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Tenants;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ConsentimientoLectura;

/// <summary>
/// La ventana del primer acceso: a quién se le ofrece la autorización única, qué deja escrito quien continúa sin darla y qué
/// pasa cuando dos Administradores responden a la vez. El candado real y la RLS los prueba la integración.
/// </summary>
public partial class ConsentimientoLecturaHandlersTests
{
    private static string Vigente => TextoAutorizacionUnica.Vigente.Version;

    // ── Continuar sin autorizar ───────────────────────────────────────────────────────

    [Fact]
    public async Task Continuar_deja_constancia_de_quien_y_que_version_sin_conceder_lectura()
    {
        // Mutante: guardar la negativa como un consentimiento, que se leería como permiso.
        var admin = Admin();
        (await Continuar(admin).Handle(Continuacion(), default)).EsExitoso.Should().BeTrue();

        var constancia = _repositorio.Continuaciones.Should().ContainSingle().Subject;
        constancia.VersionTexto.Should().Be(Vigente);
        constancia.ContinuadoPorUsuarioId.Should().Be((await admin.ObtenerUsuarioActualIdAsync())!.Value);
        _repositorio.Consentimientos.Should().BeEmpty();
        _repositorio.Candados.Should().Equal(_tenantPropio);
        _unitOfWork.VecesGuardado.Should().Be(1);
        _transaccion.Confirmadas.Should().Be(1);
    }

    [Fact]
    public async Task Dos_negativas_dejan_una_sola_constancia_y_las_dos_terminan_bien()
    {
        (await Continuar(Admin()).Handle(Continuacion(), default)).EsExitoso.Should().BeTrue();
        (await Continuar(Admin()).Handle(Continuacion(), default)).EsExitoso.Should().BeTrue();

        _repositorio.Continuaciones.Should().ContainSingle();
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Theory]
    [InlineData("vigente", false, "ConsentimientoLectura.YaDado")]
    [InlineData("vigente", true, "ConsentimientoLectura.YaDado")]
    [InlineData("revocada", false, "ConsentimientoLectura.YaDecidido")]
    [InlineData("revocada", true, null)]
    public async Task Continuar_no_contradice_lo_que_la_organizacion_ya_respondio(string estado, bool otraVersion, string? error)
    {
        // Mutantes: mirar solo la autorización vigente, o solo la de esta versión.
        Respondida(estado == "revocada", otraVersion ? "AU-TEC 0.1" : Vigente);

        var resultado = await Continuar(Admin()).Handle(Continuacion(), default);

        (resultado.EsExitoso ? null : resultado.Error.Codigo).Should().Be(error);
        _repositorio.Continuaciones.Should().HaveCount(error is null ? 1 : 0);
    }

    [Fact]
    public async Task Continuar_no_da_por_bueno_lo_que_una_autorizacion_posterior_dejo_atras()
    {
        // Mutante: responder «ya constaba» sin mirar si después se autorizó.
        (await Continuar(Admin()).Handle(Continuacion(), default)).EsExitoso.Should().BeTrue();
        (await Dar(Admin()).Handle(Solicitud(), default)).EsExitoso.Should().BeTrue();

        (await Continuar(Admin()).Handle(Continuacion(), default)).Error.Codigo.Should().Be(ConsentimientoLecturaErrores.YaDado.Codigo);
    }

    [Theory]
    [InlineData("AU-TEC 0.1", "Empresa propia", "B10380186")]
    [InlineData("AU-TEC 0.2", "Otra razón social", "B10380186")]
    [InlineData("AU-TEC 0.2", "Empresa propia", "B10380194")]
    public async Task Continuar_exige_el_texto_y_la_Empresa_que_se_mostraron(string version, string razonSocial, string cif)
    {
        var comando = new ContinuarSinAutorizarLecturaCommand(version, new EmpresaAutorizanteTec(razonSocial, cif, EmpresaPropia.EmpresaId));
        (await Continuar(Admin()).Handle(comando, default)).Error.Codigo.Should().Be(ConsentimientoLecturaErrores.TextoCambiado.Codigo);
        _repositorio.Continuaciones.Should().BeEmpty();
    }

    // ── Autorizar desde la ventana y desde «Quién lee mis documentos» ─────────────────

    [Theory]
    [InlineData("continuó")]
    [InlineData("revocó")]
    public async Task Una_ventana_que_quedo_abierta_no_reabre_lo_decidido_pero_Quien_lee_si_puede(string previo)
    {
        // Mutante: que autorizar desde la ventana no distinga su origen y reactive lo que otra persona acaba de quitar.
        if (previo == "continuó")
            _repositorio.Continuaciones.Add(ContinuacionSinAutorizacion.Registrar(Guid.NewGuid(), Vigente, DateTime.UtcNow));
        else
            Respondida(revocada: true, Vigente);

        (await Dar(Admin()).Handle(Solicitud() with { DesdePrimerAcceso = true }, default))
            .Error.Codigo.Should().Be(ConsentimientoLecturaErrores.YaDecidido.Codigo);
        _unitOfWork.VecesGuardado.Should().Be(0);

        (await Dar(Admin()).Handle(Solicitud(), default)).EsExitoso.Should().BeTrue();
        _repositorio.Consentimientos.Should().ContainSingle(c => !c.EstaRevocado);
    }

    [Fact]
    public async Task Autorizar_desde_la_ventana_funciona_si_nadie_respondio_a_esta_version()
    {
        Respondida(revocada: true, "AU-TEC 0.1");
        (await Dar(Admin()).Handle(Solicitud() with { DesdePrimerAcceso = true }, default)).EsExitoso.Should().BeTrue();
    }

    // ── Candado y autoridad ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Dar")]
    [InlineData("Continuar")]
    public async Task Lo_que_otra_persona_guarda_durante_la_espera_del_candado_cuenta(string comando)
    {
        // Mutantes: leer lo decidido antes del candado, o tomarlo fuera de la transacción.
        _repositorio.AlTomarCandado = () =>
        {
            (_transaccion.Ejecutadas > _transaccion.Confirmadas + _transaccion.Deshechas).Should().BeTrue();
            if (comando == "Dar")
                _repositorio.Continuaciones.Add(ContinuacionSinAutorizacion.Registrar(Guid.NewGuid(), Vigente, DateTime.UtcNow));
            else
                Respondida(revocada: false, Vigente);
        };

        (await Responder(comando, Admin())).Error.Codigo.Should().Be(
            comando == "Dar" ? ConsentimientoLecturaErrores.YaDecidido.Codigo : ConsentimientoLecturaErrores.YaDado.Codigo);
        (_repositorio.Consentimientos.Count + _repositorio.Continuaciones.Count).Should().Be(1);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData("Dar")]
    [InlineData("Continuar")]
    public async Task Quien_deja_de_ser_Administrador_durante_la_espera_no_guarda_nada(string comando)
    {
        // Mutante: fiarse de la autoridad comprobada antes de abrir la transacción.
        var admin = Admin();
        var id = (await admin.ObtenerUsuarioActualIdAsync())!.Value;
        _repositorio.AlTomarCandado = () => _cuentas.Retirar(id, _tenantPropio);

        (await Responder(comando, admin)).Error.Codigo.Should().Be(AutorizacionLecturaAutoridad.SoloAdministradorConCuentaPropia.Codigo);
        NadaGuardado();
    }

    [Theory]
    [InlineData("Dar", "suspendido", "Tenant.Suspendido")]
    [InlineData("Dar", "solo lectura", "Comercial.SoloLectura")]
    [InlineData("Dar", "impago", "Comercial.Suspendido")]
    [InlineData("Continuar", "suspendido", "Tenant.Suspendido")]
    [InlineData("Continuar", "solo lectura", "Comercial.SoloLectura")]
    [InlineData("Continuar", "impago", "Comercial.Suspendido")]
    public async Task Si_el_Tenant_queda_bloqueado_durante_la_espera_no_se_guarda_nada(string comando, string estado, string error)
    {
        // Mutante: fiarse del control comercial, que corrió antes de esperar el candado.
        _repositorio.AlTomarCandado = () =>
        {
            if (estado == "suspendido")
                TenantBase.Suspender();
            else
                TenantBase.VincularSuscripcionStripe("cus_1", "sub_1",
                    estado == "impago" ? EstadoComercialTenant.Suspendida : EstadoComercialTenant.SoloLectura);
        };

        (await Responder(comando, Admin())).Error.Codigo.Should().Be(error);
        NadaGuardado();
    }

    [Theory]
    [InlineData("impersonación")]
    [InlineData("impersonación de sí mismo")]
    [InlineData("otro Actor real")]
    [InlineData("sin Actor")]
    [InlineData("Sesión Privilegiada")]
    public async Task Nadie_responde_ni_ve_la_ventana_en_nombre_de_otro(string caso)
    {
        // Mutantes: conformarse con el rol efectivo, o no comparar el Actor real con la cuenta que responde.
        var admin = Admin();
        var id = (await admin.ObtenerUsuarioActualIdAsync())!.Value;
        var actor = new ActorAuditoriaFijoFalso(caso switch
        {
            "impersonación" => ActorAuditoria.Normal(Guid.NewGuid()) with { UsuarioSimuladoId = id },
            "impersonación de sí mismo" => ActorAuditoria.Normal(id) with { UsuarioSimuladoId = id },
            "otro Actor real" => ActorAuditoria.Normal(Guid.NewGuid()),
            "sin Actor" => ActorAuditoria.SinResolver,
            _ => ActorAuditoria.Normal(id),
        });
        var sesion = new SesionFija(caso == "Sesión Privilegiada" ? SesionDeSoporte() : null);

        foreach (var resultado in new[]
                 {
                     await CrearConcesion(admin, Habilitada, actor: actor, sesion: sesion).Handle(Solicitud(), default),
                     await Continuar(admin, Habilitada, actor, sesion).Handle(Continuacion(), default),
                 })
            resultado.Error.Codigo.Should().Be(DecisionesTenantTecErrores.SinActuarEnNombreDeOtro.Codigo);
        (await PrimerAcceso(admin, Habilitada, actor: actor, sesion: sesion).Handle(new(), default)).Should().BeNull();
        _repositorio.Candados.Should().BeEmpty("sin autoridad no se espera por el candado");
        NadaGuardado();
    }

    [Theory]
    [InlineData("GestorCae")]
    [InlineData("Consulta")]
    [InlineData("CoordinadorCae")]
    [InlineData(null)]
    public async Task Sin_rol_Administrador_no_se_continua_ni_se_ve_la_ventana(string? rol)
    {
        var usuario = new UsuarioConPapel(Guid.NewGuid(), rol, PapelActivo.TenantDeOrigen);
        (await Continuar(usuario).Handle(Continuacion(), default)).EsFallido.Should().BeTrue();
        (await PrimerAcceso(usuario, Habilitada).Handle(new(), default)).Should().BeNull();
        NadaGuardado();
    }

    [Theory]
    [InlineData(PapelActivo.Outbound)]
    [InlineData(PapelActivo.TenantDeOrigen)]
    public async Task El_Administrador_de_un_Operador_CAE_externo_no_continua_ni_ve_la_ventana(PapelActivo papel)
    {
        var usuario = AdministradorDeOperadorCaeExterno(papel);
        (await Continuar(usuario).Handle(Continuacion(), default))
            .Error.Codigo.Should().Be(AutorizacionLecturaAutoridad.SoloAdministradorConCuentaPropia.Codigo);
        (await PrimerAcceso(usuario, Habilitada).Handle(new(), default)).Should().BeNull();
        NadaGuardado();
    }

    // ── A quién se le ofrece ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Se_ofrece_al_Administrador_de_la_Empresa_contratista_que_aun_no_respondio()
    {
        (await PrimerAcceso(Admin(), Habilitada).Handle(new(), default))
            .Should().Be(new PrimerAccesoTecDto(Vigente, EmpresaPropia));
        _unitOfWork.VecesGuardado.Should().Be(0, "enseñar la ventana no es una respuesta");
    }

    [Theory]
    [InlineData("sin acreditar")]
    [InlineData("suspendido")]
    [InlineData("solo lectura por impago")]
    [InlineData("suspendido por impago")]
    [InlineData("otro Tenant")]
    public async Task No_se_ofrece_a_una_organizacion_que_no_toca(string caso)
    {
        var tenant = TenantContratista(acreditado: caso != "sin acreditar");
        switch (caso)
        {
            case "suspendido": tenant.Suspender(); break;
            case "solo lectura por impago": tenant.VincularSuscripcionStripe("cus_1", "sub_1", EstadoComercialTenant.SoloLectura); break;
            case "suspendido por impago": tenant.VincularSuscripcionStripe("cus_1", "sub_1", EstadoComercialTenant.Suspendida); break;
            case "otro Tenant": FijarId(tenant, Guid.NewGuid()); break;
        }

        (await PrimerAcceso(Admin(), Habilitada, tenant).Handle(new(), default)).Should().BeNull();
    }

    [Theory]
    [InlineData("autorizada", false)]
    [InlineData("autorizada con otra versión", false)]
    [InlineData("revocada", false)]
    [InlineData("revocada de otra versión", true)]
    [InlineData("continuó", false)]
    [InlineData("continuó con otra versión", true)]
    public async Task Solo_se_ofrece_si_la_organizacion_no_respondio_a_esta_version(string caso, bool seOfrece)
    {
        // Mutantes: reofrecer tras revocar, u olvidar una de las dos tablas.
        var version = caso.Contains("otra", StringComparison.Ordinal) ? "AU-TEC 0.1" : Vigente;
        if (caso.StartsWith("continuó", StringComparison.Ordinal))
            _repositorio.Continuaciones.Add(ContinuacionSinAutorizacion.Registrar(Guid.NewGuid(), version, DateTime.UtcNow));
        else
            Respondida(caso.StartsWith("revocada", StringComparison.Ordinal), version);

        ((await PrimerAcceso(Admin(), Habilitada).Handle(new(), default)) is not null).Should().Be(seOfrece);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task No_se_ofrece_sin_Empresa_propia_o_con_identificador_ambiguo(int propias)
    {
        _repositorio.Propias.Clear();
        for (var i = 0; i < propias; i++)
            _repositorio.Propias.Add(EmpresaPropia with { RazonSocial = $"Empresa {i}" });
        (await PrimerAcceso(Admin(), Habilitada).Handle(new(), default)).Should().BeNull();
    }

    [Fact]
    public async Task Apagada_no_consulta_nada()
    {
        (await PrimerAcceso(Admin(), new DisponibilidadAutorizacionUnica("Production", () => "true", () => "produccion"))
            .Handle(new(), default)).Should().BeNull();
        _cuentas.Consultas.Should().Be(0, "corre en cada navegación de cualquier cuenta");
    }

    [Fact]
    public async Task Si_solo_una_de_dos_esta_identificada_tambien_se_exige_elegirla_en_el_primer_acceso()
    {
        _repositorio.Propias.Add(new EmpresaAutorizanteTec("Segunda", null, Guid.NewGuid()));
        var oferta = await PrimerAcceso(Admin(), Habilitada).Handle(new(), default);
        oferta!.Autorizante.Should().BeNull();
        var elegida = oferta.OpcionesAutorizantes.Should().ContainSingle().Which;
        elegida.Should().Be(EmpresaPropia with { RequiereEleccion = true });
        (await Continuar(Admin()).Handle(Continuacion() with { AutorizanteMostrada = elegida }, default)).EsExitoso.Should().BeTrue();
        _repositorio.Consentimientos.Should().BeEmpty();
    }

    // ── Andamiaje ─────────────────────────────────────────────────────────────────────

    private static ContinuarSinAutorizarLecturaCommand Continuacion() => new(Vigente, EmpresaPropia);

    private ContinuarSinAutorizarLecturaCommandHandler Continuar(ICurrentUserService usuario) => Continuar(usuario, Habilitada);

    private ContinuarSinAutorizarLecturaCommandHandler Continuar(ICurrentUserService usuario, DisponibilidadAutorizacionUnica? publicacion,
        IActorAuditoria? actor = null, ISesionPrivilegiadaActual? sesion = null) =>
        new(_repositorio, usuario, TimeProvider.System, _unitOfWork, new AutorizacionInbound(usuario), sesion ?? new SesionFija(null),
            actor ?? new ActorDelUsuario(usuario), new TenantActualFalso(_tenantPropio), _cuentas, new QueryContextFalso(_repositorio),
            _transaccion, TenantsConBase(), publicacion);

    private ObtenerPrimerAccesoTecQueryHandler PrimerAcceso(ICurrentUserService usuario, DisponibilidadAutorizacionUnica? publicacion,
        Tenant? tenant = null, IActorAuditoria? actor = null, ISesionPrivilegiadaActual? sesion = null)
    {
        var tenants = new TenantsQueryContextFalso();
        tenants.ListaTenants.Add(tenant ?? TenantContratista());
        return new(new QueryContextFalso(_repositorio), tenants, usuario, new AutorizacionInbound(usuario), sesion ?? new SesionFija(null),
            actor ?? new ActorDelUsuario(usuario), new TenantActualFalso(_tenantPropio), _cuentas, publicacion);
    }

    private Task<Result> Responder(string comando, ICurrentUserService usuario) => comando == "Dar"
        ? Dar(usuario).Handle(Solicitud() with { DesdePrimerAcceso = true }, default)
        : Continuar(usuario).Handle(Continuacion(), default);

    private Tenant? _tenantBase;

    /// <summary>El Tenant propietario que ven los dos Commands.</summary>
    private Tenant TenantBase => _tenantBase ??= TenantContratista();

    private TenantsQueryContextFalso TenantsConBase()
    {
        var tenants = new TenantsQueryContextFalso();
        tenants.ListaTenants.Add(TenantBase);
        return tenants;
    }

    private Tenant TenantContratista(bool acreditado = true)
    {
        var tenant = new Tenant("Empresa contratista");
        FijarId(tenant, _tenantPropio);
        if (acreditado)
            tenant.MarcarComoParticipanteTec();
        return tenant;
    }

    private static void FijarId(Tenant tenant, Guid id) => typeof(Tenant).GetProperty(nameof(Tenant.Id))!.SetValue(tenant, id);

    private void Respondida(bool revocada, string version)
    {
        var consentimiento = ConsentimientoLecturaDocumental.Otorgar(Guid.NewGuid(), version, DateTime.UtcNow.AddMinutes(-5));
        if (revocada)
            consentimiento.Revocar(Guid.NewGuid(), DateTime.UtcNow);
        _repositorio.Consentimientos.Add(consentimiento);
    }

    private void NadaGuardado()
    {
        _repositorio.Consentimientos.Should().BeEmpty();
        _repositorio.Continuaciones.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    private static SesionPrivilegiadaActiva SesionDeSoporte() =>
        (SesionPrivilegiadaActiva)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SesionPrivilegiadaActiva));

    private sealed class SesionFija(SesionPrivilegiadaActiva? sesion) : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) => Task.FromResult(sesion);
        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) => Task.FromResult(sesion);
    }

    /// <summary>El Actor real es la propia cuenta, sin impersonación.</summary>
    private sealed class ActorDelUsuario(ICurrentUserService usuario) : IActorAuditoria
    {
        public async Task<ActorAuditoria> ObtenerAsync() => ActorAuditoria.Normal(await usuario.ObtenerUsuarioActualIdAsync());
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => null;
    }
}
