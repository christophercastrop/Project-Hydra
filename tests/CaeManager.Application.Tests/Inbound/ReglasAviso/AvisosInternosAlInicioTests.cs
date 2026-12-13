using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ReglasAviso;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Configuracion;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ReglasAviso;

public sealed class AvisosInternosAlInicioTests
{
    private static readonly DateOnly Dia = new(2025, 1, 15);
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _persona = Guid.NewGuid();
    private readonly Guid _centro = Guid.NewGuid();
    private readonly DatosReglasAviso _datos = new();
    private readonly RelojInicio _reloj = new();

    private sealed class RelojInicio : TimeProvider
    {
        public DateOnly Hoy { get; set; } = Dia;
        public override DateTimeOffset GetUtcNow() => new(Hoy.ToDateTime(new TimeOnly(10, 0), DateTimeKind.Utc));
    }

    public AvisosInternosAlInicioTests()
    {
        _datos.Catalogo.Add(new() { Id = _centro, Nombre = "Nave" });
        _datos.Cartera = new AlcanceDatosServiceFalso(centroIdsParaGestion: [_centro]);
    }

    private Task<IReadOnlyList<AvisoInternoAlInicioDto>> LeerAsync(
        ActorAuditoria? actor = null, Guid? origen = null) =>
        new ObtenerAvisosInternosAlInicioQueryHandler(new TenantActualFijo(_tenant),
            new CurrentUserServiceFalso(_persona, "GestorCae", origen ?? _tenant),
            new ActorAuditoriaFijoFalso(actor ?? ActorAuditoria.Normal(_persona)), _datos, _datos,
            _datos.Cartera, _datos, _reloj, new(true)).Handle(new(), CancellationToken.None);

    private static void Sellar(EntidadConTenant entidad, Guid tenant) =>
        typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(entidad, tenant);

    private void Entregar(Guid? destinatario = null, Guid? tenant = null, bool resumen = false,
        CanalAvisoInbound canal = CanalAvisoInbound.InicioSesion, bool confirmar = true, int dias = 0, bool correo = true)
    {
        var fecha = Dia.AddDays(dias);
        var pauta = resumen ? PautaAvisoInbound.ResumenSemanal(fecha.DayOfWeek) : PautaAvisoInbound.DocumentoNuevo();
        var regla = ReglaAvisoTenantInbound.Propia($"Regla {dias}", pauta, fecha, true);
        regla.EditarMensaje(correo, true, "Asunto reservado", "Texto reservado");
        Sellar(regla, tenant ?? _tenant);
        _datos.Filas.Add(regla);
        var id = Guid.NewGuid();
        _datos.Hechos.Add(new(id, EstadoParaAvisoInbound.PendienteDeValidar, fecha, false, CentroId: _centro));
        var aviso = AvisoProgramadoInbound.Programar(Guid.NewGuid(), regla, resumen ? null : id, fecha);
        Sellar(aviso, tenant ?? _tenant);
        aviso.AgregarEntrega(regla, destinatario ?? _persona, canal);
        if (correo && canal == CanalAvisoInbound.InicioSesion)
            aviso.AgregarEntrega(regla, destinatario ?? _persona, CanalAvisoInbound.Correo);
        foreach (var entrega in aviso.Entregas)
            Sellar(entrega, tenant ?? _tenant);
        if (confirmar)
        {
            var ahora = fecha.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            var intento = aviso.Reservar(ahora);
            aviso.ConfirmarEntrega(aviso.Entregas.Single(e => e.Canal == canal).Id, intento, ahora);
        }
        _datos.Programados.Add(aviso);
    }

    [Fact]
    public async Task Solo_la_entrega_confirmada_de_sesion_propia_aunque_el_correo_siga_pendiente()
    {
        _reloj.Hoy = Dia.AddDays(4);
        Entregar();
        Entregar(destinatario: Guid.NewGuid(), dias: 1);
        Entregar(tenant: Guid.NewGuid(), dias: 2);
        Entregar(canal: CanalAvisoInbound.Correo, dias: 3);
        Entregar(confirmar: false, dias: 4);

        (await LeerAsync()).Should().Equal(new AvisoInternoAlInicioDto(EstadoParaAvisoInbound.PendienteDeValidar, "Nave", Dia));
        (await LeerAsync(origen: Guid.NewGuid())).Should().BeEmpty();
    }

    [Fact]
    public async Task La_sesion_sin_correo_exige_el_tenant_firmado_en_la_entrega_y_en_la_ocurrencia()
    {
        Entregar(correo: false);
        var aviso = _datos.Programados.Single();
        var entrega = aviso.Entregas.Single();
        (await LeerAsync()).Should().ContainSingle();

        Sellar(entrega, Guid.NewGuid());
        (await LeerAsync()).Should().BeEmpty();
        Sellar(entrega, _tenant);
        Sellar(aviso, Guid.NewGuid());
        (await LeerAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task La_revocacion_de_cartera_impide_volver_a_leer_el_centro()
    {
        Entregar();
        (await LeerAsync()).Should().ContainSingle();
        _datos.Cartera = new AlcanceDatosServiceFalso(centroIdsParaGestion: []);
        (await LeerAsync()).Should().BeEmpty();
        _datos.CentrosConsultados.Should().Equal(_centro);
    }

    [Fact]
    public async Task Apagado_no_consulta_ni_la_sesion_ni_el_repositorio()
    {
        var consulta = new ObtenerAvisosInternosAlInicioQueryHandler(null!,
            null!, null!, null!, null!, null!, null!, _reloj, new(false));
        (await consulta.Handle(new(), default)).Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_linea_con_usuario_simulado_o_sesion_privilegiada_no_lee_hechos()
    {
        Entregar();
        (await LeerAsync(ActorAuditoria.Normal(_persona) with { UsuarioSimuladoId = _persona })).Should().BeEmpty();
        (await LeerAsync(new ActorAuditoria(_persona, null, TipoViaAcceso.SesionPrivilegiada, Guid.NewGuid()))).Should().BeEmpty();
        _datos.Linea = false;
        (await LeerAsync()).Should().BeEmpty();
        _datos.CentrosConsultados.Should().BeEmpty();
    }

    [Fact]
    public async Task El_resumen_solo_muestra_centros_con_hechos_visibles_y_sin_salud()
    {
        Entregar(resumen: true);
        var otro = Guid.NewGuid();
        _datos.Catalogo.Add(new() { Id = otro, Nombre = "Otro" });
        _datos.Hechos.Add(_datos.Hechos[0] with { CentroId = otro, HechoId = Guid.NewGuid() });
        (await LeerAsync()).Should().Equal(new AvisoInternoAlInicioDto(null, "Nave", Dia));
        _datos.Hechos[0] = _datos.Hechos[0] with { RevelaSalud = true };
        (await LeerAsync()).Should().BeEmpty();
        _datos.CentrosConsultados.Should().NotContain(otro);
    }

    [Fact]
    public async Task No_atribuye_el_hecho_a_otro_centro_de_la_regla()
    {
        Entregar();
        _datos.Hechos[0] = _datos.Hechos[0] with { HechoId = Guid.NewGuid() };
        (await LeerAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task El_mismo_hecho_de_otro_dia_no_acredita_la_entrega()
    {
        Entregar();
        _reloj.Hoy = Dia.AddDays(1);
        (await LeerAsync()).Should().ContainSingle();
        _datos.Hechos[0] = _datos.Hechos[0] with { Desde = _reloj.Hoy };
        (await LeerAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task El_resumen_anterior_deja_de_mostrarse_al_llegar_el_siguiente_dia_previsto()
    {
        Entregar(resumen: true);
        _reloj.Hoy = Dia.AddDays(6);
        (await LeerAsync()).Should().ContainSingle();
        _reloj.Hoy = Dia.AddDays(7);
        (await LeerAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Una_entrega_confirmada_se_muestra_tambien_en_el_centro_veintiuno()
    {
        Entregar();
        _datos.Cartera = new AlcanceDatosServiceFalso();
        for (var i = 0; i < 20; i++)
            _datos.Catalogo.Add(new() { Id = Guid.NewGuid(), Nombre = $"Centro {i}" });

        (await LeerAsync()).Should().ContainSingle().Which.Centro.Should().Be("Nave");
        _datos.CentrosConsultados.Should().HaveCount(21).And.Contain(_centro);
    }

    [Fact]
    public async Task Diez_entregas_resueltas_no_ocultan_la_primera_vigente()
    {
        _reloj.Hoy = Dia.AddDays(10);
        for (var dia = 0; dia <= 10; dia++)
            Entregar(dias: dia);
        _datos.Hechos.RemoveRange(1, 10);

        (await LeerAsync()).Should().ContainSingle().Which.Fecha.Should().Be(Dia);
        _datos.CentrosConsultados.Should().Equal(_centro);
    }

    [Fact]
    public async Task Acota_las_entregas_y_ordena_por_fecha_descendente()
    {
        _reloj.Hoy = Dia.AddDays(10);
        for (var dia = 0; dia <= 10; dia++)
            Entregar(dias: dia);

        var filas = await LeerAsync();
        filas.Should().HaveCount(10);
        filas.Select(f => f.Fecha).Should().Equal(Enumerable.Range(1, 10).Reverse().Select(Dia.AddDays));
        _datos.CentrosConsultados.Should().Equal(_centro);
    }
}
