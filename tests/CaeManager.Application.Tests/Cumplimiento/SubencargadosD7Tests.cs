using CaeManager.Application.Common;
using CaeManager.Application.Cumplimiento;
using CaeManager.Application.Cumplimiento.Subencargados;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Application.Tests.Plataforma;
using CaeManager.Domain.Common;
using CaeManager.Domain.Cumplimiento;
using CaeManager.Domain.Cumplimiento.Subencargados;
using CaeManager.Domain.Plataforma;
using CaeManager.Domain.Tenants;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Cumplimiento;

/// <summary>
/// #2010, D-7: aviso de un subencargado nuevo a todos los Tenants propietarios, activación solo con aviso
/// Enviado de hace al menos 30 días en cada uno, y objeción solo del Administrador del Tenant propietario, con su
/// efecto en la IA. El aislamiento real por Tenant (RLS, WITH CHECK, sin UPDATE ni DELETE) lo prueba la suite de
/// integración en CI (<c>SubencargadosBajoRlsTests</c>).
/// </summary>
public class SubencargadosD7Tests
{
    private static readonly DateTime Inicio = new(2026, 11, 16, 9, 0, 0, DateTimeKind.Utc);
    private static readonly Guid ActorPlataforma = Guid.NewGuid();
    private static readonly Guid TenantA = Guid.NewGuid();
    private static readonly Guid TenantB = Guid.NewGuid();

    private readonly SubencargadoRepositoryFalso _repositorio = new();
    private readonly RelojManual _reloj = new(Inicio);
    private readonly TransaccionConCerrojo _transaccion;

    public SubencargadosD7Tests()
    {
        _transaccion = new(_repositorio);
        _repositorio.TenantsActivos.AddRange([TenantA, TenantB]);
        _repositorio.Administradores[TenantA] = [new(Guid.NewGuid(), "admin.a@example.test")];
        _repositorio.Administradores[TenantB] = [new(Guid.NewGuid(), "admin.b1@example.test"), new(Guid.NewGuid(), "admin.b2@example.test")];
    }

    private Subencargado Avisado(bool admiteExclusion = true)
    {
        var subencargado = new Subencargado(
            "Proveedor de IA", "Lectura asistida de documentos", "UE; sin transferencia", admiteExclusion,
            admiteExclusion ? ConmutadorExclusionSubencargado.Ia : null, ActorPlataforma, Inicio);
        subencargado.MarcarAvisado(Inicio);
        _repositorio.Subencargados[subencargado.Id] = subencargado;
        return subencargado;
    }

    private static CurrentUserServiceFalso ActorConDobleFactor() =>
        new(ActorPlataforma, "Administrador", Guid.NewGuid(), tieneDobleFactorActivo: true, superoTotp: true);

    // ---------- Activar ----------

    private ActivarSubencargadoCommandHandler Activador(
        ICurrentUserService? usuario = null, IAutorizacionAdminPlataforma? autorizacion = null, SesionPrivilegiadaActiva? sesion = null) =>
        new(usuario ?? ActorConDobleFactor(), new SesionFalsa(sesion), autorizacion ?? AutorizacionAdminPlataformaFalsa.Global(),
            _repositorio, _repositorio, _transaccion, _transaccion, _reloj);

    [Fact]
    public async Task Sin_bloqueo_no_se_activa_aunque_consten_todos_los_avisos_y_haya_vencido_el_plazo()
    {
        var subencargado = Avisado();
        _repositorio.AvisoGuardado(TenantA, subencargado.Id, FaseAvisoCambioSubencargado.Enviado, Inicio);
        _repositorio.AvisoGuardado(TenantB, subencargado.Id, FaseAvisoCambioSubencargado.Enviado, Inicio);
        _reloj.Ahora = Inicio.AddDays(30);
        _repositorio.BloqueoDisponible = false;

        var resultado = await Activador().Handle(new ActivarSubencargadoCommand(subencargado.Id), default);

        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        subencargado.Estado.Should().Be(EstadoSubencargado.Avisado);
        _repositorio.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Sin_bloqueo_no_se_prepara_ni_se_envia_el_primer_aviso()
    {
        var subencargado = Avisado();
        var correo = new CorreoFalso(_repositorio);
        _repositorio.BloqueoDisponible = false;

        var resultado = await Avisador(correo).Handle(new AvisarCambioSubencargadoCommand(subencargado.Id), default);

        resultado.Valor.Interrumpido.Should().BeTrue();
        correo.Enviados.Should().BeEmpty();
        _repositorio.Avisos.Should().BeEmpty();
        _repositorio.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Sin_bloqueo_no_se_objeta_ni_se_retira_el_subencargado_avisado()
    {
        var subencargado = Avisado();
        var tenant = TenantPropietario();
        var objetor = Objetor(new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador", tenant), tenant);
        var retirada = new RetirarSubencargadoCommandHandler(
            ActorConDobleFactor(), new SesionFalsa(null), AutorizacionAdminPlataformaFalsa.Global(),
            _repositorio, _repositorio, _transaccion, _reloj);
        _repositorio.BloqueoDisponible = false;

        var objecion = await objetor.Handle(new ObjetarSubencargadoCommand(subencargado.Id, "Motivo", tenant), default);
        var resultado = await retirada.Handle(new RetirarSubencargadoCommand(subencargado.Id, "Fin", subencargado.Version), default);

        objecion.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        _repositorio.Objeciones.Should().BeEmpty();
        subencargado.Estado.Should().Be(EstadoSubencargado.Avisado);
        _repositorio.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Activar_cierra_las_altas_dentro_de_la_transaccion_despues_de_comprobar_y_antes_de_releer_y_guardar()
    {
        var subencargado = Avisado();
        _repositorio.AvisoGuardado(TenantA, subencargado.Id, FaseAvisoCambioSubencargado.Enviado, Inicio);
        _repositorio.AvisoGuardado(TenantB, subencargado.Id, FaseAvisoCambioSubencargado.Enviado, Inicio);
        _reloj.Ahora = Inicio.AddDays(30);

        var resultado = await Activador().Handle(new ActivarSubencargadoCommand(subencargado.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : null);
        _transaccion.CerradoDentroDeLaTransaccion.Should().BeTrue("fuera de una transacción el LOCK TABLE no retendría nada");
        _transaccion.LecturasDeTenantsAlCerrar.Should().Be(1, "el cerrojo va tras la comprobación por Tenant, que no puede ir dentro");
        _repositorio.LecturasDeTenants.Should().Be(2, "con el cerrojo tomado se relee la lista de Tenants propietarios");
        _transaccion.GuardadosAlCerrar.Should().Be(0, "el Activo se guarda con las altas ya cerradas");
        _transaccion.GuardadosAlConfirmar.Should().Be(1, "y dentro de la misma transacción, que es la que suelta el cerrojo");
    }

    [Fact]
    public async Task Un_Tenant_propietario_dado_de_alta_durante_la_comprobacion_impide_activar()
    {
        var subencargado = Avisado();
        _repositorio.AvisoGuardado(TenantA, subencargado.Id, FaseAvisoCambioSubencargado.Enviado, Inicio);
        _repositorio.AvisoGuardado(TenantB, subencargado.Id, FaseAvisoCambioSubencargado.Enviado, Inicio);
        _reloj.Ahora = Inicio.AddDays(30);
        _transaccion.AlCerrar = () => _repositorio.TenantsActivos.Add(Guid.NewGuid());

        var resultado = await Activador().Handle(new ActivarSubencargadoCommand(subencargado.Id), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue("el Tenant nuevo no tiene aviso ni ha corrido su plazo");
        resultado.Error.Codigo.Should().Be(ErroresSubencargado.AltaDeTenantDuranteLaActivacion.Codigo);
        subencargado.Estado.Should().Be(EstadoSubencargado.Avisado, "sigue avisable: Avisar rechaza un subencargado Activo");
        _repositorio.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Con_el_plazo_vencido_y_un_aviso_Enviado_en_cada_Tenant_se_activa()
    {
        var subencargado = Avisado();
        _repositorio.AvisoGuardado(TenantA, subencargado.Id, FaseAvisoCambioSubencargado.Enviado, Inicio);
        _repositorio.AvisoGuardado(TenantB, subencargado.Id, FaseAvisoCambioSubencargado.Enviado, Inicio);
        _reloj.Ahora = Inicio.AddDays(30);

        var resultado = await Activador().Handle(new ActivarSubencargadoCommand(subencargado.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : null);
        subencargado.Estado.Should().Be(EstadoSubencargado.Activo);
        subencargado.ActivadoPorUsuarioId.Should().Be(ActorPlataforma);
        _repositorio.VecesGuardado.Should().Be(1);
    }

    [Theory]
    [InlineData(FaseAvisoCambioSubencargado.Preparado)]
    [InlineData(FaseAvisoCambioSubencargado.NoConfirmado)]
    public async Task Un_Tenant_cuyo_aviso_no_consta_como_Enviado_impide_activar(FaseAvisoCambioSubencargado fase)
    {
        var subencargado = Avisado();
        _repositorio.AvisoGuardado(TenantA, subencargado.Id, FaseAvisoCambioSubencargado.Enviado, Inicio);
        _repositorio.AvisoGuardado(TenantB, subencargado.Id, fase, Inicio);
        _reloj.Ahora = Inicio.AddDays(45);

        var resultado = await Activador().Handle(new ActivarSubencargadoCommand(subencargado.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Subencargado.NoActivable");
        resultado.Error.Mensaje.Should().Contain("Un Tenant propietario no tiene un aviso enviado");
        subencargado.Estado.Should().Be(EstadoSubencargado.Avisado);
        _repositorio.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Un_Tenant_avisado_hace_menos_de_treinta_dias_impide_activar_aunque_el_resto_haya_vencido()
    {
        var subencargado = Avisado();
        _repositorio.AvisoGuardado(TenantA, subencargado.Id, FaseAvisoCambioSubencargado.Enviado, Inicio);
        _repositorio.AvisoGuardado(TenantB, subencargado.Id, FaseAvisoCambioSubencargado.Enviado, Inicio.AddDays(20));
        _reloj.Ahora = Inicio.AddDays(35);

        var resultado = await Activador().Handle(new ActivarSubencargadoCommand(subencargado.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Subencargado.NoActivable");
        subencargado.Estado.Should().Be(EstadoSubencargado.Avisado);
    }

    [Fact]
    public async Task Antes_de_treinta_dias_desde_el_aviso_no_se_activa_y_el_error_dice_la_fecha()
    {
        var subencargado = Avisado();
        _repositorio.AvisoGuardado(TenantA, subencargado.Id, FaseAvisoCambioSubencargado.Enviado, Inicio);
        _repositorio.AvisoGuardado(TenantB, subencargado.Id, FaseAvisoCambioSubencargado.Enviado, Inicio);
        _reloj.Ahora = Inicio.AddDays(29);

        var resultado = await Activador().Handle(new ActivarSubencargadoCommand(subencargado.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Subencargado.NoActivable");
        resultado.Error.Mensaje.Should().Contain("30 días").And.Contain(Inicio.AddDays(30).ToString("dd'/'MM'/'yyyy", System.Globalization.CultureInfo.InvariantCulture));
        subencargado.Estado.Should().Be(EstadoSubencargado.Avisado);
    }

    [Fact]
    public async Task Sin_Tenants_propietarios_se_activa_al_vencer_el_plazo()
    {
        var subencargado = Avisado();
        _repositorio.TenantsActivos.Clear();
        _reloj.Ahora = Inicio.AddDays(30);

        var resultado = await Activador().Handle(new ActivarSubencargadoCommand(subencargado.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : null);
        subencargado.Estado.Should().Be(EstadoSubencargado.Activo);
    }

    [Fact]
    public async Task El_plazo_de_un_Tenant_avisado_mas_tarde_vence_justo_a_los_treinta_dias_de_su_aviso()
    {
        var subencargado = Avisado();
        var avisoTardio = Inicio.AddDays(5);
        _repositorio.AvisoGuardado(TenantA, subencargado.Id, FaseAvisoCambioSubencargado.Enviado, Inicio);
        _repositorio.AvisoGuardado(TenantB, subencargado.Id, FaseAvisoCambioSubencargado.Enviado, avisoTardio);

        _reloj.Ahora = avisoTardio + Subencargado.PlazoMinimoAviso - TimeSpan.FromTicks(1);
        (await Activador().Handle(new ActivarSubencargadoCommand(subencargado.Id), CancellationToken.None))
            .Error.Codigo.Should().Be("Subencargado.NoActivable", "un instante antes de los 30 días del aviso de ese Tenant");
        subencargado.Estado.Should().Be(EstadoSubencargado.Avisado);

        _reloj.Ahora = avisoTardio + Subencargado.PlazoMinimoAviso;
        (await Activador().Handle(new ActivarSubencargadoCommand(subencargado.Id), CancellationToken.None))
            .EsExitoso.Should().BeTrue("justo a los 30 días, sí");
    }

    [Fact]
    public async Task Sin_concesion_global_en_Sesion_Privilegiada_o_sin_segundo_factor_no_se_activa()
    {
        var subencargado = Avisado();
        _repositorio.AvisoGuardado(TenantA, subencargado.Id, FaseAvisoCambioSubencargado.Enviado, Inicio);
        _repositorio.AvisoGuardado(TenantB, subencargado.Id, FaseAvisoCambioSubencargado.Enviado, Inicio);
        _reloj.Ahora = Inicio.AddDays(31);
        var comando = new ActivarSubencargadoCommand(subencargado.Id);

        (await Activador(autorizacion: AutorizacionAdminPlataformaFalsa.AcotadaA(TenantA, TenantB)).Handle(comando, CancellationToken.None))
            .Error.Codigo.Should().Be("Subencargado.SoloActorDePlataforma", "una concesión acotada no es la global");
        (await Activador(sesion: Sesion(CapacidadPrivilegio.AdminPlataforma)).Handle(comando, CancellationToken.None))
            .Error.Codigo.Should().Be("Subencargado.SoloActorDePlataforma");
        (await Activador(usuario: new CurrentUserServiceFalso(ActorPlataforma, "Administrador", tieneDobleFactorActivo: false)).Handle(comando, CancellationToken.None))
            .Error.Codigo.Should().Be("Subencargado.SinDobleFactor");
        (await Activador(usuario: new CurrentUserServiceFalso(ActorPlataforma, "Administrador", superoTotp: false)).Handle(comando, CancellationToken.None))
            .Error.Codigo.Should().Be("Subencargado.TotpNoVerificado");

        subencargado.Estado.Should().Be(EstadoSubencargado.Avisado);
    }

    // ---------- Avisar ----------

    private AvisarCambioSubencargadoCommandHandler Avisador(CorreoFalso correo) =>
        new(ActorConDobleFactor(), new SesionFalsa(null), AutorizacionAdminPlataformaFalsa.Global(), _repositorio, correo, _repositorio, _transaccion, _reloj);

    private Subencargado Propuesto()
    {
        var subencargado = new Subencargado(
            "Proveedor de IA", "Lectura asistida de documentos", "UE; sin transferencia", true,
            ConmutadorExclusionSubencargado.Ia, ActorPlataforma, Inicio);
        _repositorio.Subencargados[subencargado.Id] = subencargado;
        return subencargado;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_retirada_durante_el_primer_correo_conserva_su_resultado_y_detiene_el_lote(bool mismoTenant)
    {
        if (mismoTenant)
            _repositorio.TenantsActivos.Remove(TenantA);
        var propuesta = Avisado();
        var correo = new CorreoFalso(_repositorio)
        {
            AlEnviar = () =>
            {
                _transaccion.Abierta.Should().BeFalse();
                propuesta.Retirar("Fin", Inicio.AddMinutes(1));
            }
        };

        var resultado = await Avisador(correo).Handle(new AvisarCambioSubencargadoCommand(propuesta.Id), CancellationToken.None);

        resultado.Valor.Should().Be(new ResultadoAvisoSubencargado(1, 0, 0, 0, Interrumpido: true));
        correo.Enviados.Should().ContainSingle();
        _repositorio.Avisos.Select(a => a.Aviso.Fase).Should().Equal(
            FaseAvisoCambioSubencargado.Preparado, FaseAvisoCambioSubencargado.Enviado);
    }

    [Fact]
    public async Task Avisar_guarda_cada_envio_en_el_Tenant_del_destinatario_antes_del_correo_y_despues_su_resultado()
    {
        var subencargado = Propuesto();
        var correo = new CorreoFalso(_repositorio);

        var resultado = await Avisador(correo).Handle(new AvisarCambioSubencargadoCommand(subencargado.Id), CancellationToken.None);

        resultado.Valor.Should().Be(new ResultadoAvisoSubencargado(2, 0, 0, 0));
        subencargado.Estado.Should().Be(EstadoSubencargado.Avisado);
        subencargado.FechaMinimaActivacionUtc.Should().Be(Inicio.AddDays(30));

        correo.Enviados.Select(e => e.Destinatario).Should().BeEquivalentTo(
            ["admin.a@example.test", "admin.b1@example.test", "admin.b2@example.test"]);
        correo.Enviados.Should().OnlyContain(e => e.PreparadoGuardadoAlEnviar,
            "ningún correo sale sin su fila Preparado ya guardada");

        _repositorio.Avisos.Where(a => a.TenantId == TenantA).Select(a => a.Aviso.Fase).Should().Equal(
            FaseAvisoCambioSubencargado.Preparado, FaseAvisoCambioSubencargado.Enviado);
        _repositorio.Avisos.Count(a => a.TenantId == TenantB).Should().Be(4, "dos Administradores, dos fases cada uno");
        _repositorio.Avisos.Should().OnlyContain(a => a.Aviso.AvisadoPorUsuarioId == ActorPlataforma);
        correo.Enviados.Should().OnlyContain(e => e.Cuerpo.Contains("Proveedor de IA") && e.Cuerpo.Contains("16/12/2026"));
        correo.Enviados.Should().OnlyContain(e => e.Cuerpo.Contains("puede objetar") && !e.Cuerpo.Contains("respondiendo") && !e.Cuerpo.Contains("desde TALVEG"),
            "el aviso conserva su redacción y responder al correo no registra una objeción");
    }

    [Fact]
    public void El_aviso_de_un_subencargado_excluible_dice_que_ese_Tenant_propietario_dejara_de_usarlo()
    {
        var cuerpo = AvisarCambioSubencargadoCommandHandler.Cuerpo(Propuesto(), Inicio.AddDays(30));

        cuerpo.Should().Contain("Si objetas, tu organización dejará de usar este subencargado");
        cuerpo.Should().NotContain("sin penalización", "si se puede excluir, el efecto de objetar es dejar de usarlo (D-7)");
    }

    [Fact]
    public void El_aviso_de_un_subencargado_no_excluible_dice_que_ese_Tenant_propietario_puede_resolver_sin_penalizacion()
    {
        var noExcluible = new Subencargado(
            "Alojamiento", "Infraestructura de la plataforma", "UE; sin transferencia", false, null, ActorPlataforma, Inicio);

        var cuerpo = AvisarCambioSubencargadoCommandHandler.Cuerpo(noExcluible, Inicio.AddDays(30));

        cuerpo.Should().Contain("podrá resolver el contrato sin penalización",
            "D-7: si no se puede dejar de usarlo, el Tenant propietario puede resolver sin penalización");
        cuerpo.Should().NotContain("dejará de usar");
    }

    [Fact]
    public async Task Cada_Tenant_recibe_su_propia_fecha_minima_su_aviso_mas_treinta_dias()
    {
        var subencargado = Propuesto();
        _repositorio.Administradores[TenantB] = [];
        await Avisador(new CorreoFalso(_repositorio)).Handle(new AvisarCambioSubencargadoCommand(subencargado.Id), CancellationToken.None);

        // TenantB recibe a su Administrador diez días después: su plazo cuenta desde ese envío, no desde el primero.
        _repositorio.Administradores[TenantB] = [new(Guid.NewGuid(), "admin.b.tardio@example.test")];
        _reloj.Ahora = Inicio.AddDays(10);
        var correo = new CorreoFalso(_repositorio);
        (await Avisador(correo).Handle(new AvisarCambioSubencargadoCommand(subencargado.Id), CancellationToken.None))
            .Valor.Should().Be(new ResultadoAvisoSubencargado(1, 1, 0, 0));

        var cuerpo = correo.Enviados.Should().ContainSingle().Subject.Cuerpo;
        cuerpo.Should().Contain("26/12/2026", "diez días después del primer aviso, más treinta");
        cuerpo.Should().NotContain("16/12/2026", "la fecha mínima global sería una promesa falsa para este Tenant");
    }

    [Fact]
    public async Task Un_correo_no_confirmado_queda_NoConfirmado_y_no_cuenta_como_aviso_para_activar()
    {
        var subencargado = Propuesto();
        var correo = new CorreoFalso(_repositorio, fallan: ["admin.a@example.test"]);

        var resultado = await Avisador(correo).Handle(new AvisarCambioSubencargadoCommand(subencargado.Id), CancellationToken.None);

        resultado.Valor.Should().Be(new ResultadoAvisoSubencargado(1, 0, 1, 0));
        _repositorio.Avisos.Where(a => a.TenantId == TenantA).Select(a => a.Aviso.Fase).Should().Equal(
            FaseAvisoCambioSubencargado.Preparado, FaseAvisoCambioSubencargado.NoConfirmado);

        _reloj.Ahora = Inicio.AddDays(31);
        var activacion = await Activador().Handle(new ActivarSubencargadoCommand(subencargado.Id), CancellationToken.None);
        activacion.Error.Codigo.Should().Be("Subencargado.NoActivable");

        // El reintento solo vuelve a avisar al Tenant sin aviso Enviado, y su plazo cuenta desde este envío.
        var reintento = await Avisador(new CorreoFalso(_repositorio)).Handle(new AvisarCambioSubencargadoCommand(subencargado.Id), CancellationToken.None);
        reintento.Valor.Should().Be(new ResultadoAvisoSubencargado(1, 1, 0, 0));
        subencargado.AvisadoEnUtc.Should().Be(Inicio, "un reenvío no mueve la fecha mínima del subencargado");

        (await Activador().Handle(new ActivarSubencargadoCommand(subencargado.Id), CancellationToken.None))
            .Error.Codigo.Should().Be("Subencargado.NoActivable", "el aviso del reintento tiene menos de 30 días");

        _reloj.Ahora = Inicio.AddDays(61);
        (await Activador().Handle(new ActivarSubencargadoCommand(subencargado.Id), CancellationToken.None)).EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Un_Tenant_sin_Administrador_con_correo_queda_sin_destinatario_y_sin_aviso()
    {
        var subencargado = Propuesto();
        _repositorio.Administradores[TenantB] = [];

        var resultado = await Avisador(new CorreoFalso(_repositorio)).Handle(new AvisarCambioSubencargadoCommand(subencargado.Id), CancellationToken.None);

        resultado.Valor.Should().Be(new ResultadoAvisoSubencargado(1, 0, 0, 1));
        _repositorio.Avisos.Should().NotContain(a => a.TenantId == TenantB);
    }

    [Fact]
    public async Task Con_una_transaccion_abierta_o_cambios_ajenos_no_sale_ningun_correo()
    {
        var subencargado = Propuesto();
        var correo = new CorreoFalso(_repositorio);

        _repositorio.HayTransaccionAbierta = true;
        (await Avisador(correo).Handle(new AvisarCambioSubencargadoCommand(subencargado.Id), CancellationToken.None))
            .Error.Codigo.Should().Be("Subencargado.EnvioNoAislado");

        _repositorio.HayTransaccionAbierta = false;
        _repositorio.CambioAjenoPendiente = true;
        (await Avisador(correo).Handle(new AvisarCambioSubencargadoCommand(subencargado.Id), CancellationToken.None))
            .Error.Codigo.Should().Be("Subencargado.EnvioNoAislado");

        correo.Enviados.Should().BeEmpty();
        subencargado.Estado.Should().Be(EstadoSubencargado.Propuesto);
    }

    [Fact]
    public async Task Avisar_lo_niega_a_quien_no_es_Actor_de_Plataforma_TALVEG_con_concesion_global()
    {
        var subencargado = Propuesto();
        var correo = new CorreoFalso(_repositorio);
        var handler = new AvisarCambioSubencargadoCommandHandler(
            ActorConDobleFactor(), new SesionFalsa(null), AutorizacionAdminPlataformaFalsa.SinNada(), _repositorio, correo, _repositorio, _transaccion, _reloj);

        (await handler.Handle(new AvisarCambioSubencargadoCommand(subencargado.Id), CancellationToken.None))
            .Error.Codigo.Should().Be("Subencargado.SoloActorDePlataforma");
        correo.Enviados.Should().BeEmpty();
    }

    // ---------- Objetar ----------

    private readonly TenantsQueryContextFalso _tenants = new();
    private readonly AdministracionEnBaseFalsa _administracion = new();
    private readonly SeleccionFalsa _seleccion = new();

    private sealed class AdministracionEnBaseFalsa : IAdministradorDelTenantPropietario
    {
        public bool Vigente { get; set; } = true;
        public List<(Guid Usuario, Guid Tenant)> Consultas { get; } = [];

        public Task<bool> EsAdministradorEnBaseAsync(Guid usuarioId, Guid tenantId, CancellationToken cancellationToken = default)
        {
            Consultas.Add((usuarioId, tenantId));
            return Task.FromResult(Vigente);
        }
    }

    private sealed class SeleccionFalsa : ICoordenadaSesionPrivilegiada
    {
        public bool HaySeleccionada { get; set; }
    }

    private ObjetarSubencargadoCommandHandler Objetor(
        ICurrentUserService usuario, Guid tenantActual, SesionPrivilegiadaActiva? sesion = null, IAutorizacionAdminPlataforma? autorizacion = null)
    {
        _repositorio.TenantDeLaSesion = tenantActual;
        return new(usuario, new TenantActualFalso(tenantActual), new SesionFalsa(sesion),
            autorizacion ?? AutorizacionAdminPlataformaFalsa.SinNada(), _tenants, _administracion, _repositorio, _transaccion, _reloj);
    }

    private Guid TenantPropietario(bool esPlataforma = false)
    {
        var tenant = new Tenant(esPlataforma ? "TALVEG" : "Tenant propietario");
        if (esPlataforma)
            tenant.MarcarComoPlataforma();
        _tenants.ListaTenants.Add(tenant);
        return tenant.Id;
    }

    [Fact]
    public async Task Si_la_retirada_gana_el_bloqueo_no_se_registra_la_objecion()
    {
        var propuesta = Avisado(admiteExclusion: false);
        var tenant = TenantPropietario();
        _repositorio.AlBloquear = () =>
        {
            _transaccion.Abierta.Should().BeTrue();
            propuesta.Retirar("Fin", Inicio.AddMinutes(1));
        };

        var resultado = await Objetor(new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador", tenant), tenant)
            .Handle(new ObjetarSubencargadoCommand(propuesta.Id, "Objeción", tenant), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Subencargado.NoAdmiteObjecion");
        _repositorio.Objeciones.Should().BeEmpty();
        _repositorio.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task La_objecion_del_Administrador_a_un_subencargado_excluible_apaga_la_IA_solo_para_su_Tenant()
    {
        var subencargado = Avisado(admiteExclusion: true);
        var tenant = TenantPropietario();
        var otroTenant = TenantPropietario();
        var administrador = Guid.NewGuid();

        var resultado = await Objetor(new CurrentUserServiceFalso(administrador, "Administrador", tenant), tenant)
            .Handle(new ObjetarSubencargadoCommand(subencargado.Id, "No queremos tratamiento con IA", tenant), CancellationToken.None);

        resultado.Valor.Should().Be(EfectoObjecionSubencargado.ExcluidoParaElTenant);
        var (tenantDeLaFila, objecion) = _repositorio.Objeciones.Should().ContainSingle().Subject;
        tenantDeLaFila.Should().Be(tenant);
        objecion.UsuarioId.Should().Be(administrador);
        objecion.Conmutador.Should().Be(ConmutadorExclusionSubencargado.Ia);

        var instrucciones = new InstruccionTratamientoIaTenantPropietarioRepositoryFalso();
        instrucciones.Agregar(new InstruccionTratamientoIaTenantPropietario(
            "v1", "v1", Inicio, OrigenInstruccionTratamientoIa.AltaManualPlataforma, ActorPlataforma));
        var gate = new InstruccionTratamientoIaService(instrucciones, _repositorio);

        (await gate.EstaHabilitadaAsync(tenant)).Should().BeTrue(
            "avisado y sin activar, el Tenant que objetó todavía no usa este subencargado: la objeción queda registrada y no apaga nada");

        subencargado.Activar(Inicio.AddDays(30), 0, ActorPlataforma);
        (await gate.EstaHabilitadaAsync(tenant)).Should().BeFalse("activo, el Tenant que objetó deja de usar la IA");
        (await gate.EstaHabilitadaAsync(otroTenant)).Should().BeTrue("la objeción no frena el subencargado para los demás");
        instrucciones.Filas.Should().OnlyContain(i => i.RevocadaEnUtc == null, "la objeción excluye, no revoca la instrucción concedida");
        (await gate.TieneInstruccionVigenteAsync(tenant)).Should().BeTrue("la instrucción sigue vigente: solo la IA está apagada");
        (await new CaeManager.Application.Cumplimiento.Queries.ObtenerEstadoTratamientoIaActual.ObtenerEstadoTratamientoIaActualQueryHandler(
                gate, new TenantActualFalso(tenant))
            .Handle(new CaeManager.Application.Cumplimiento.Queries.ObtenerEstadoTratamientoIaActual.ObtenerEstadoTratamientoIaActualQuery(), CancellationToken.None))
            .Should().Be(new CaeManager.Application.Cumplimiento.Queries.ObtenerEstadoTratamientoIaActual.EstadoTratamientoIaActualDto(
                InstruccionVigente: true, IaExcluidaPorObjecion: true),
                "la pantalla no debe decir «sin instrucción vigente» cuando la causa es la objeción");

        subencargado.Retirar("Se sustituye el proveedor", Inicio.AddDays(40));
        (await gate.EstaHabilitadaAsync(tenant)).Should().BeTrue("retirado el subencargado, su exclusión ya no aplica");
        instrucciones.Filas.Should().OnlyContain(i => i.RevocadaEnUtc == null);
    }

    [Fact]
    public async Task La_objecion_a_un_subencargado_ya_activo_apaga_la_IA_desde_ese_momento()
    {
        var subencargado = Avisado(admiteExclusion: true);
        subencargado.Activar(Inicio.AddDays(30), 0, ActorPlataforma);
        var tenant = TenantPropietario();
        var instrucciones = new InstruccionTratamientoIaTenantPropietarioRepositoryFalso();
        instrucciones.Agregar(new InstruccionTratamientoIaTenantPropietario(
            "v1", "v1", Inicio, OrigenInstruccionTratamientoIa.AltaManualPlataforma, ActorPlataforma));
        var gate = new InstruccionTratamientoIaService(instrucciones, _repositorio);
        (await gate.EstaHabilitadaAsync(tenant)).Should().BeTrue("control: antes de objetar, la IA está habilitada");

        (await Objetor(new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador", tenant), tenant)
            .Handle(new ObjetarSubencargadoCommand(subencargado.Id, "No queremos IA", tenant), CancellationToken.None)).EsExitoso.Should().BeTrue();

        (await gate.EstaHabilitadaAsync(tenant)).Should().BeFalse();
        instrucciones.Filas.Should().OnlyContain(i => i.RevocadaEnUtc == null);
    }

    [Fact]
    public async Task La_objecion_a_un_subencargado_no_excluible_registra_la_resolucion_sin_penalizacion_y_no_toca_la_IA()
    {
        var subencargado = Avisado(admiteExclusion: false);
        var tenant = TenantPropietario();

        var resultado = await Objetor(new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador", tenant), tenant)
            .Handle(new ObjetarSubencargadoCommand(subencargado.Id, "Ubicación no aceptable", tenant), CancellationToken.None);

        resultado.Valor.Should().Be(EfectoObjecionSubencargado.ResolucionSinPenalizacionDisponible);
        _repositorio.Objeciones.Should().ContainSingle().Which.Objecion.Conmutador.Should().BeNull();
        (await _repositorio.ExcluyeConmutadorAsync(tenant, ConmutadorExclusionSubencargado.Ia)).Should().BeFalse();
    }

    public static TheoryData<string, string> RolesQueNoObjetan() => new()
    {
        { "GestorCae", "un Gestor CAE del Tenant propietario" },
        { "DireccionCae", "Dirección CAE" },
        { "CoordinadorCae", "un Coordinador CAE" },
        { "Consulta", "Consulta" },
        { "Cliente", "el rol Cliente" },
    };

    [Theory]
    [MemberData(nameof(RolesQueNoObjetan))]
    public async Task Solo_el_Administrador_objeta(string rol, string quien)
    {
        var subencargado = Avisado();
        var tenant = TenantPropietario();

        var resultado = await Objetor(new CurrentUserServiceFalso(Guid.NewGuid(), rol, tenant), tenant)
            .Handle(new ObjetarSubencargadoCommand(subencargado.Id, "Motivo", tenant), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Subencargado.SoloAdministradorDelTenantPropietario", quien + " no objeta");
        _repositorio.Objeciones.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Administrador", "el Administrador de un Operador CAE externo que opera el Tenant")]
    [InlineData("GestorCae", "el Gestor CAE de un Operador CAE externo, con Asignación de Cartera en el Tenant")]
    public async Task Quien_opera_el_Tenant_desde_un_Operador_CAE_externo_no_objeta(string rol, string quien)
    {
        var subencargado = Avisado();
        var tenant = TenantPropietario();
        var operadorCaeExterno = TenantPropietario();

        var resultado = await Objetor(new CurrentUserServiceFalso(Guid.NewGuid(), rol, operadorCaeExterno), tenant)
            .Handle(new ObjetarSubencargadoCommand(subencargado.Id, "Motivo", tenant), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Subencargado.SoloAdministradorDelTenantPropietario", quien + " no objeta");
        _repositorio.Objeciones.Should().BeEmpty();
    }

    [Theory]
    [InlineData(CapacidadPrivilegio.Impersonacion)]
    [InlineData(CapacidadPrivilegio.SoporteLectura)]
    [InlineData(CapacidadPrivilegio.BreakGlass)]
    public async Task En_una_Sesion_Privilegiada_nadie_objeta_aunque_el_Usuario_simulado_sea_el_Administrador(CapacidadPrivilegio capacidad)
    {
        var subencargado = Avisado();
        var tenant = TenantPropietario();
        var sesion = Sesion(capacidad) with { TenantObjetivoId = tenant };

        var resultado = await Objetor(new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador", tenant), tenant, sesion)
            .Handle(new ObjetarSubencargadoCommand(subencargado.Id, "Motivo", tenant), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Subencargado.SoloAdministradorDelTenantPropietario");
        _repositorio.Objeciones.Should().BeEmpty();
    }

    [Fact]
    public async Task El_Actor_de_Plataforma_TALVEG_no_objeta_ni_desde_su_Tenant_ni_con_rol_de_Administrador()
    {
        var subencargado = Avisado();
        var plataforma = TenantPropietario(esPlataforma: true);
        var tenant = TenantPropietario();

        var desdePlataforma = await Objetor(new CurrentUserServiceFalso(ActorPlataforma, "Administrador", plataforma), plataforma)
            .Handle(new ObjetarSubencargadoCommand(subencargado.Id, "Motivo", plataforma), CancellationToken.None);
        desdePlataforma.Error.Codigo.Should().Be("Subencargado.SoloAdministradorDelTenantPropietario", "el Tenant de Plataforma no objeta");

        var conConcesionGlobal = await Objetor(
                new CurrentUserServiceFalso(ActorPlataforma, "Administrador", tenant), tenant,
                autorizacion: AutorizacionAdminPlataformaFalsa.Global())
            .Handle(new ObjetarSubencargadoCommand(subencargado.Id, "Motivo", tenant), CancellationToken.None);
        conConcesionGlobal.Error.Codigo.Should().Be("Subencargado.SoloAdministradorDelTenantPropietario",
            "quien propone el subencargado no objeta en nombre de un Tenant propietario");

        _repositorio.Objeciones.Should().BeEmpty();
    }

    [Fact]
    public async Task Una_segunda_objecion_del_mismo_Tenant_se_rechaza_y_no_se_objeta_lo_no_avisado()
    {
        var subencargado = Avisado();
        var tenant = TenantPropietario();
        var administrador = new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador", tenant);

        (await Objetor(administrador, tenant).Handle(new ObjetarSubencargadoCommand(subencargado.Id, "Motivo", tenant), CancellationToken.None))
            .EsExitoso.Should().BeTrue();
        (await Objetor(administrador, tenant).Handle(new ObjetarSubencargadoCommand(subencargado.Id, "Otra vez", tenant), CancellationToken.None))
            .Error.Codigo.Should().Be("Subencargado.YaObjetado");

        var propuesto = Propuesto();
        (await Objetor(administrador, tenant).Handle(new ObjetarSubencargadoCommand(propuesto.Id, "Motivo", tenant), CancellationToken.None))
            .Error.Codigo.Should().Be("Subencargado.NoAdmiteObjecion");

        _repositorio.Objeciones.Should().ContainSingle();
    }

    [Fact]
    public async Task Si_otra_peticion_del_mismo_Tenant_objeta_entre_la_comprobacion_y_el_guardado_responde_YaObjetado()
    {
        var subencargado = Avisado();
        var tenant = TenantPropietario();
        var objetor = Objetor(new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador", tenant), tenant);
        // La otra petición pasó la misma comprobación y guarda antes: el índice único deja solo una.
        _repositorio.AntesDeGuardarObjecion = () =>
        {
            _repositorio.AntesDeGuardarObjecion = null;
            _repositorio.Objeciones.Add((tenant, new ObjecionSubencargado(subencargado, Guid.NewGuid(), "La otra", Inicio)));
        };

        var resultado = await objetor.Handle(new ObjetarSubencargadoCommand(subencargado.Id, "Motivo", tenant), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Subencargado.YaObjetado", "la carrera se responde igual que una segunda objeción");
        _repositorio.Objeciones.Should().ContainSingle().Which.Objecion.Motivo.Should().Be("La otra");
        _repositorio.HayCambiosPendientes.Should().BeFalse("el lote perdedor se descarta");
    }

    [Fact]
    public async Task Cada_vista_usa_su_autorizacion_y_solo_la_organizacion_ve_sus_objeciones()
    {
        var propuesto = Propuesto();
        var avisado = Avisado();
        var retirado = Avisado();
        retirado.Retirar("Fin", Inicio);
        var tenant = TenantPropietario();
        var otro = TenantPropietario();
        var administrador = new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador", tenant);
        var objetor = Objetor(administrador, tenant);
        var organizacion = new CatalogoSubencargados(new PuertaAccesoDatos(), administrador, new TenantActualFalso(tenant),
            new SesionFalsa(null), _seleccion, _administracion, AutorizacionAdminPlataformaFalsa.SinNada(), _tenants, _repositorio);
        var plataforma = new CatalogoSubencargados(new PuertaAccesoDatos(), ActorConDobleFactor(), new TenantActualFalso(tenant),
            new SesionFalsa(null), _seleccion, _administracion, AutorizacionAdminPlataformaFalsa.Global(), _tenants, _repositorio);
        var ct = CancellationToken.None;

        (await organizacion.ListarAsync(false, otro, ct)).EsFallido.Should().BeTrue();
        (await organizacion.ListarAsync(true, null, ct)).EsFallido.Should().BeTrue();
        (await plataforma.ListarAsync(false, tenant, ct)).EsFallido.Should().BeTrue();
        (await objetor.Handle(new ObjetarSubencargadoCommand(avisado.Id, "Motivo", otro), ct)).EsFallido.Should().BeTrue();
        _repositorio.Objeciones.Should().BeEmpty();
        _repositorio.Objeciones.Add((otro, new ObjecionSubencargado(avisado, Guid.NewGuid(), "Ajena", Inicio)));
        var fila = (await organizacion.ListarAsync(false, tenant, ct)).Valor.Should().ContainSingle().Which;
        fila.Id.Should().Be(avisado.Id);
        fila.TenantPropietarioId.Should().Be(tenant);
        fila.Objetado.Should().BeFalse();
        fila.FechaMinimaActivacionUtc.Should().BeNull();
        (await objetor.Handle(new ObjetarSubencargadoCommand(avisado.Id, "Motivo", tenant), ct)).EsExitoso.Should().BeTrue();
        (await organizacion.ListarAsync(false, tenant, ct)).Valor.Single().Objetado.Should().BeTrue();

        var todas = (await plataforma.ListarAsync(true, null, ct)).Valor;
        todas.Select(s => s.Id).Should().BeEquivalentTo(new[] { propuesto.Id, avisado.Id, retirado.Id });
        todas.Should().OnlyContain(s => !s.Objetado && s.TenantPropietarioId == null);
    }

    [Fact]
    public async Task Al_perder_el_rol_en_base_no_se_consultan_ni_registran_objeciones_con_la_sesion_anterior()
    {
        var avisado = Avisado();
        var tenant = TenantPropietario();
        var usuarioId = Guid.NewGuid();
        var usuario = new CurrentUserServiceFalso(usuarioId, "Administrador", tenant);
        var objetor = Objetor(usuario, tenant);
        var catalogo = new CatalogoSubencargados(new PuertaAccesoDatos(), usuario, new TenantActualFalso(tenant),
            new SesionFalsa(null), _seleccion, _administracion, AutorizacionAdminPlataformaFalsa.SinNada(), _tenants, _repositorio);
        (await catalogo.ListarAsync(false, tenant)).Valor.Should().ContainSingle();

        _administracion.Vigente = false;
        var lectura = await catalogo.ListarAsync(false, tenant);
        var escritura = await objetor.Handle(new ObjetarSubencargadoCommand(avisado.Id, "Motivo", tenant), CancellationToken.None);

        lectura.Error.Codigo.Should().Be(ErroresSubencargado.SoloAdministradorDelTenantPropietario.Codigo);
        escritura.Error.Codigo.Should().Be(ErroresSubencargado.SoloAdministradorDelTenantPropietario.Codigo);
        _administracion.Consultas.Should().Equal((usuarioId, tenant), (usuarioId, tenant), (usuarioId, tenant));
        _repositorio.Objeciones.Should().BeEmpty();
    }

    [Fact]
    public async Task El_catalogo_de_Plataforma_rechaza_una_sesion_privilegiada_caducada_aun_seleccionada()
    {
        Propuesto();
        var catalogo = new CatalogoSubencargados(new PuertaAccesoDatos(), ActorConDobleFactor(), new TenantActualFalso(TenantA),
            new SesionFalsa(null), _seleccion, _administracion, AutorizacionAdminPlataformaFalsa.Global(), _tenants, _repositorio);
        (await catalogo.ListarAsync(true, null)).Valor.Should().ContainSingle();

        _seleccion.HaySeleccionada = true;
        var lectura = await catalogo.ListarAsync(true, null);
        lectura.Error.Codigo.Should().Be(ErroresSubencargado.SoloActorDePlataforma.Codigo);
    }

    [Theory]
    [MemberData(nameof(RechazosDeActorDePlataforma))]
    public async Task El_catalogo_de_Plataforma_exige_concesion_global_y_segundo_factor_sin_sesion_privilegiada(string caso)
    {
        var (usuario, autorizacion, sesion, codigo) = Rechazo(caso);
        var handler = new CatalogoSubencargados(new PuertaAccesoDatos(), usuario, new TenantActualFalso(TenantA),
            new SesionFalsa(sesion), _seleccion, _administracion, autorizacion, _tenants, _repositorio);
        var resultado = await handler.ListarAsync(true, null, CancellationToken.None);
        resultado.Error.Codigo.Should().Be(codigo);
    }

    [Fact]
    public async Task No_se_retira_si_ha_cambiado_desde_la_confirmacion()
    {
        var subencargado = Avisado();
        var handler = new RetirarSubencargadoCommandHandler(
            ActorConDobleFactor(), new SesionFalsa(null), AutorizacionAdminPlataformaFalsa.Global(), _repositorio, _repositorio, _transaccion, _reloj);
        foreach (var version in new[] { Guid.NewGuid(), Guid.Empty })
        {
            var resultado = await handler.Handle(new RetirarSubencargadoCommand(subencargado.Id, "Fin", version), CancellationToken.None);
            resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        }
        subencargado.Estado.Should().Be(EstadoSubencargado.Avisado);
        _repositorio.VecesGuardado.Should().Be(0);
    }

    // ---------- Proponer y retirar ----------

    [Fact]
    public async Task Proponer_da_de_alta_el_subencargado_propuesto_atribuido_al_Actor_de_Plataforma_TALVEG()
    {
        var handler = new ProponerSubencargadoCommandHandler(
            ActorConDobleFactor(), new SesionFalsa(null), AutorizacionAdminPlataformaFalsa.Global(), _repositorio, _repositorio, _reloj);

        var resultado = await handler.Handle(
            new ProponerSubencargadoCommand("Proveedor", "Finalidad", "UE", true, ConmutadorExclusionSubencargado.Ia), CancellationToken.None);

        var subencargado = _repositorio.Subencargados[resultado.Valor];
        subencargado.Estado.Should().Be(EstadoSubencargado.Propuesto);
        subencargado.PropuestoPorUsuarioId.Should().Be(ActorPlataforma);
    }

    [Fact]
    public async Task Retirar_deja_el_subencargado_retirado_y_una_segunda_vez_falla()
    {
        var subencargado = Avisado();
        var handler = new RetirarSubencargadoCommandHandler(
            ActorConDobleFactor(), new SesionFalsa(null), AutorizacionAdminPlataformaFalsa.Global(), _repositorio, _repositorio, _transaccion, _reloj);

        (await handler.Handle(new RetirarSubencargadoCommand(subencargado.Id, "Sustituido", subencargado.Version), CancellationToken.None)).EsExitoso.Should().BeTrue();
        subencargado.Estado.Should().Be(EstadoSubencargado.Retirado);
        (await handler.Handle(new RetirarSubencargadoCommand(subencargado.Id, "Otra vez", subencargado.Version), CancellationToken.None))
            .Error.Codigo.Should().Be("Subencargado.YaRetirado");
    }

    public static TheoryData<string> RechazosDeActorDePlataforma() =>
        new() { "acotada", "sesion", "sin concesion", "sin doble factor", "sin totp" };

    private (ICurrentUserService Usuario, IAutorizacionAdminPlataforma Autorizacion, SesionPrivilegiadaActiva? Sesion, string Codigo) Rechazo(string caso) =>
        caso switch
        {
            "acotada" => (ActorConDobleFactor(), AutorizacionAdminPlataformaFalsa.AcotadaA(TenantA, TenantB), null, "Subencargado.SoloActorDePlataforma"),
            "sesion" => (ActorConDobleFactor(), AutorizacionAdminPlataformaFalsa.Global(), Sesion(CapacidadPrivilegio.AdminPlataforma), "Subencargado.SoloActorDePlataforma"),
            "sin concesion" => (ActorConDobleFactor(), AutorizacionAdminPlataformaFalsa.SinNada(), null, "Subencargado.SoloActorDePlataforma"),
            "sin doble factor" => (new CurrentUserServiceFalso(ActorPlataforma, "Administrador", tieneDobleFactorActivo: false),
                AutorizacionAdminPlataformaFalsa.Global(), null, "Subencargado.SinDobleFactor"),
            _ => (new CurrentUserServiceFalso(ActorPlataforma, "Administrador", superoTotp: false),
                AutorizacionAdminPlataformaFalsa.Global(), null, "Subencargado.TotpNoVerificado"),
        };

    [Theory]
    [MemberData(nameof(RechazosDeActorDePlataforma))]
    public async Task Proponer_lo_niega_fuera_del_Actor_de_Plataforma_TALVEG_global_con_segundo_factor(string caso)
    {
        var (usuario, autorizacion, sesion, codigo) = Rechazo(caso);
        var handler = new ProponerSubencargadoCommandHandler(usuario, new SesionFalsa(sesion), autorizacion, _repositorio, _repositorio, _reloj);

        var resultado = await handler.Handle(
            new ProponerSubencargadoCommand("Proveedor", "Finalidad", "UE", true, ConmutadorExclusionSubencargado.Ia), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(codigo, caso);
        _repositorio.Subencargados.Should().BeEmpty();
        _repositorio.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(RechazosDeActorDePlataforma))]
    public async Task Retirar_lo_niega_fuera_del_Actor_de_Plataforma_TALVEG_global_con_segundo_factor(string caso)
    {
        var subencargado = Avisado();
        var (usuario, autorizacion, sesion, codigo) = Rechazo(caso);
        var handler = new RetirarSubencargadoCommandHandler(usuario, new SesionFalsa(sesion), autorizacion, _repositorio, _repositorio, _transaccion, _reloj);

        var resultado = await handler.Handle(new RetirarSubencargadoCommand(subencargado.Id, "Sustituido", subencargado.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(codigo, caso);
        subencargado.Estado.Should().Be(EstadoSubencargado.Avisado);
        _repositorio.VecesGuardado.Should().Be(0);
    }

    // ---------- Dobles ----------

    private static SesionPrivilegiadaActiva Sesion(CapacidadPrivilegio capacidad) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), capacidad,
            capacidad == CapacidadPrivilegio.Impersonacion ? Guid.NewGuid() : null);

    private sealed class SesionFalsa(SesionPrivilegiadaActiva? sesion) : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) => Task.FromResult(sesion);
        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) => Task.FromResult(sesion);
    }

    /// <summary>
    /// Transacción y cerrojo de las altas de Tenant propietario en memoria. Anota en qué orden ocurre cada cosa respecto
    /// del repositorio, y <see cref="AlCerrar"/> simula el alta que otra petición confirma justo antes de que el cerrojo
    /// se conceda: lo que PostgreSQL hace esperar al <c>LOCK TABLE</c> hasta que esa alta termina.
    /// </summary>
    private sealed class TransaccionConCerrojo(SubencargadoRepositoryFalso repositorio) : ITransaccionDeComando, ICerrojoAltasTenantPropietario
    {
        public bool Abierta { get; private set; }
        public bool CerradoDentroDeLaTransaccion { get; private set; }
        public int? LecturasDeTenantsAlCerrar { get; private set; }
        public int? GuardadosAlCerrar { get; private set; }
        public int GuardadosAlConfirmar { get; private set; }
        public Action? AlCerrar { get; set; }

        public async Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            Abierta = true;
            try
            {
                var resultado = await operacion(cancellationToken);
                GuardadosAlConfirmar = repositorio.VecesGuardado;
                return resultado;
            }
            finally
            {
                Abierta = false;
            }
        }

        public Task CerrarAsync(CancellationToken cancellationToken = default)
        {
            CerradoDentroDeLaTransaccion = Abierta;
            LecturasDeTenantsAlCerrar = repositorio.LecturasDeTenants;
            GuardadosAlCerrar = repositorio.VecesGuardado;
            AlCerrar?.Invoke();
            return Task.CompletedTask;
        }
    }

    private sealed class TenantActualFalso(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    private sealed class RelojManual(DateTime inicio) : TimeProvider
    {
        public DateTime Ahora { get; set; } = inicio;
        public override DateTimeOffset GetUtcNow() => new(Ahora, TimeSpan.Zero);
    }

    private sealed class CorreoFalso(SubencargadoRepositoryFalso repositorio, string[]? fallan = null) : IEmailService
    {
        public Action? AlEnviar { get; init; }
        public List<(string Destinatario, string Cuerpo, bool PreparadoGuardadoAlEnviar)> Enviados { get; } = [];

        public Task<Result> EnviarAsync(
            string destinatarioEmail, string asunto, string cuerpoHtml, TipoAvisoCorreo tipo, string? responderA = null,
            CancellationToken cancellationToken = default)
        {
            var preparadoGuardado = !repositorio.HayCambiosPendientes
                && repositorio.Avisos.Any(a => a.Aviso.Fase == FaseAvisoCambioSubencargado.Preparado
                                               && repositorio.Avisos.Count(b => b.Aviso.EnvioId == a.Aviso.EnvioId) == 1);
            AlEnviar?.Invoke();
            Enviados.Add((destinatarioEmail, cuerpoHtml, preparadoGuardado));
            return Task.FromResult(fallan?.Contains(destinatarioEmail) == true
                ? Result.Fallo(Error.Crear("Correo.Fallo", "No se pudo enviar."))
                : Result.Exito());
        }
    }
}
