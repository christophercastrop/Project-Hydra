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

    private async Task<IReadOnlyList<AvisoInternoAlInicioDto>> LeerAsync(
        ActorAuditoria? actor = null, Guid? origen = null) => (await ConsultarAsync(actor, origen)).Elementos;

    private Task<AvisosAlInicioDto> ConsultarAsync(
        ActorAuditoria? actor = null, Guid? origen = null, string rolEfectivo = "GestorCae") =>
        new ObtenerAvisosInternosAlInicioQueryHandler(new TenantActualFijo(_tenant),
            new CurrentUserServiceFalso(_persona, rolEfectivo, origen ?? _tenant),
            new ActorAuditoriaFijoFalso(actor ?? ActorAuditoria.Normal(_persona)), _datos, _datos,
            _datos.Cartera, _datos, _reloj, new(true)).Handle(new(), CancellationToken.None);

    private static void Sellar(EntidadConTenant entidad, Guid tenant) =>
        typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(entidad, tenant);

    private void Entregar(Guid? destinatario = null, Guid? tenant = null, bool resumen = false,
        CanalAvisoInbound canal = CanalAvisoInbound.InicioSesion, bool confirmar = true, int dias = 0, bool correo = true,
        Guid? centro = null, int? venceEn = null, bool soloCentro = false, Guid[]? origenes = null)
    {
        var fecha = Dia.AddDays(dias);
        var pauta = resumen ? PautaAvisoInbound.ResumenSemanal(fecha.DayOfWeek)
            : venceEn is { } diasHastaVencer ? PautaAvisoInbound.Vencimiento(diasHastaVencer) : PautaAvisoInbound.DocumentoNuevo();
        var regla = ReglaAvisoTenantInbound.Propia($"Regla {dias}", pauta, fecha, !soloCentro,
            [_centro], new HashSet<Guid> { _centro });
        regla.EditarMensaje(correo, true, "Asunto reservado", "Texto reservado");
        Sellar(regla, tenant ?? _tenant);
        _datos.Filas.Add(regla);
        var id = Guid.NewGuid();
        var estado = venceEn switch
        {
            null => EstadoParaAvisoInbound.PendienteDeValidar,
            0 when fecha < _reloj.Hoy => EstadoParaAvisoInbound.Vencido,
            _ => EstadoParaAvisoInbound.Vigente,
        };
        _datos.Hechos.Add(new(id, estado, fecha, false, venceEn is null ? null : fecha.AddDays(venceEn.Value),
            CentroId: centro ?? _centro));
        var aviso = AvisoProgramadoInbound.Programar(Guid.NewGuid(), regla, resumen ? null : id, fecha, centrosOrigen: origenes);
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
        (await consulta.Handle(new(), default)).Elementos.Should().BeEmpty();
    }

    [Fact]
    public async Task La_capacidad_de_gestion_sin_el_rol_efectivo_de_gestor_cae_no_da_avisos()
    {
        Entregar();
        (await ConsultarAsync(rolEfectivo: "CoordinadorCae")).Elementos.Should().BeEmpty();
        _datos.CentrosConsultados.Should().BeEmpty();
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
        _datos.CentrosConsultados.Should().Equal(_centro);
    }

    [Fact]
    public async Task El_vencimiento_es_el_del_hecho_aunque_se_avise_una_semana_antes()
    {
        Entregar(venceEn: 7);
        (await LeerAsync()).Should().ContainSingle().Which.Vencimiento.Should().Be(Dia.AddDays(7));
    }

    [Fact]
    public async Task Solo_valora_los_centros_de_las_ocurrencias_dentro_de_la_ventana_inclusiva()
    {
        _datos.Cartera = new AlcanceDatosServiceFalso();
        var otro = Guid.NewGuid();
        _datos.Catalogo.Add(new() { Id = otro, Nombre = "Almacén" });
        Entregar(dias: -396, centro: otro);
        Entregar(dias: -395, soloCentro: true);
        (await LeerAsync()).Should().ContainSingle().Which.DiaPrevisto.Should().Be(Dia.AddDays(-395));
        _datos.CentrosConsultados.Should().Equal(_centro);
    }

    [Fact]
    public async Task La_operacion_acotada_solo_lee_el_cliente_empresarial_autorizado_aunque_ambos_tengan_entrega()
    {
        var otro = Guid.NewGuid();
        _datos.Catalogo.Add(new() { Id = otro, Nombre = "Almacén" });
        _datos.Cartera = new AlcanceDatosServiceFalso();
        _datos.ClientesEmpresariales = [_centro];
        Entregar();
        Entregar(centro: otro);
        (await LeerAsync()).Should().ContainSingle().Which.Centro.Should().Be("Nave");
        _datos.CentrosConsultados.Should().Equal(_centro);
    }

    [Fact]
    public async Task El_resumen_nombra_los_tres_primeros_Centros_y_cuenta_solo_los_demas_con_hechos_visibles()
    {
        Entregar(resumen: true);
        _datos.Cartera = new AlcanceDatosServiceFalso();
        foreach (var nombre in new[] { "Dársena", "Base", "Almacén", "Central" })
        {
            var id = Guid.NewGuid();
            _datos.Catalogo.Add(new() { Id = id, Nombre = nombre });
            _datos.Hechos.Add(_datos.Hechos[0] with { CentroId = id, HechoId = Guid.NewGuid() });
        }
        _datos.Catalogo.Add(new() { Id = Guid.NewGuid(), Nombre = "Anexo sin hechos" });

        var fila = (await LeerAsync()).Should().ContainSingle().Which;
        fila.Centro.Should().Be("Almacén, Base, Central");
        fila.CentrosAdicionales.Should().Be(2);
    }

    [Fact]
    public async Task El_resumen_ocupa_una_fila_y_distingue_la_lectura_parcial_del_fallo_total()
    {
        Entregar(resumen: true);
        var otro = Guid.NewGuid();
        _datos.Catalogo.Add(new() { Id = otro, Nombre = "Almacén" });
        _datos.Cartera = new AlcanceDatosServiceFalso();
        _datos.Hechos.Add(_datos.Hechos[0] with { CentroId = otro, HechoId = Guid.NewGuid() });
        var completo = await ConsultarAsync();
        completo.Elementos.Should().ContainSingle().Which.Centro.Should().Be("Almacén, Nave");
        completo.HayMas.Should().BeFalse();
        _datos.CentrosFallidos.Add(otro);
        var parcial = await ConsultarAsync();
        parcial.Elementos.Should().ContainSingle().Which.Centro.Should().Be("Nave");
        parcial.LecturaIncompleta.Should().BeTrue();
        parcial.Error.Should().BeFalse();
        _datos.CentrosFallidos.Add(_centro);
        var fallo = await ConsultarAsync();
        fallo.Error.Should().BeTrue();
        fallo.Elementos.Should().BeEmpty();
    }

    [Fact]
    public async Task La_entrega_conserva_su_pauta_al_cambiar_el_canal_y_el_umbral_hasta_la_pausa()
    {
        Entregar(venceEn: 7, origenes: [_centro]);
        var regla = _datos.Filas.Single();
        regla.EditarMensaje(true, false, "Otro", "Texto");
        regla.Editar("Nombre", PautaAvisoInbound.Vencimiento(15), Dia);
        var otro = Guid.NewGuid();
        regla.EditarCentrosVisibles(false, [otro], new HashSet<Guid> { otro, _centro }, Dia, true);
        (await LeerAsync()).Should().ContainSingle().Which.Centro.Should().Be("Nave");
        _datos.Cartera = new AlcanceDatosServiceFalso(centroIdsParaGestion: [otro]);
        (await LeerAsync()).Should().BeEmpty();
        _datos.Cartera = new AlcanceDatosServiceFalso();
        regla.CambiarEstado(false, Dia);
        (await LeerAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_cien_Centros_el_resumen_lee_toda_su_procedencia_en_un_lote(bool procedeDeUno)
    {
        _datos.Cartera = new AlcanceDatosServiceFalso();
        for (var i = 0; i < 99; i++)
            _datos.Catalogo.Add(new() { Id = Guid.NewGuid(), Nombre = $"Zona {i}" });
        Entregar(resumen: true, origenes: procedeDeUno ? [_centro] : _datos.Catalogo.Select(c => c.Id).ToArray());
        var pagina = await ConsultarAsync();
        pagina.Elementos.Should().ContainSingle().Which.Centro.Should().Be("Nave");
        pagina.LecturaIncompleta.Should().BeFalse();
        _datos.CentrosConsultados.Should().HaveCount(procedeDeUno ? 1 : 100);
        _datos.LotesConsultados.Should().Be(1);
    }

    [Theory]
    [InlineData(32, true)]
    [InlineData(33, true)]
    [InlineData(33, false)]
    public async Task El_ultimo_Centro_por_nombre_aporta_el_vencido_solo_con_C1_activa(int cuantos, bool activa)
    {
        _datos.Cartera = new AlcanceDatosServiceFalso();
        _datos.CaducidadesActivas = activa;
        for (var i = 1; i < cuantos; i++)
        {
            var id = Guid.NewGuid();
            _datos.Catalogo.Add(new() { Id = id, Nombre = $"Centro {i:D2}" });
            Entregar(centro: id, origenes: [id]);
        }
        Entregar(dias: -1, venceEn: 0, origenes: [_centro]);

        var pagina = await ConsultarAsync();

        _datos.LotesConsultados.Should().Be(1);
        _datos.CentrosConsultados.Should().HaveCount(activa ? cuantos : cuantos - 1);
        pagina.LecturaIncompleta.Should().BeFalse();
        pagina.TotalElementos.Should().Be(activa ? cuantos : cuantos - 1);
        var esperados = Enumerable.Range(1, activa ? 9 : 10).Select(i =>
            new AvisoInternoAlInicioDto(EstadoParaAvisoInbound.PendienteDeValidar, $"Centro {i:D2}", Dia)).ToList();
        if (activa)
            esperados.Insert(0, new(EstadoParaAvisoInbound.Vencido, "Nave", Dia.AddDays(-1), Dia.AddDays(-1)));
        pagina.Elementos.Should().Equal(esperados);
    }

    [Fact]
    public async Task Una_revocacion_durante_el_lote_excluye_el_Centro_del_resumen_y_del_total()
    {
        var otro = Guid.NewGuid();
        _datos.Catalogo.Add(new() { Id = otro, Nombre = "Almacén" });
        _datos.Cartera = new AlcanceDatosServiceFalso();
        _datos.ClientesEmpresariales = [_centro, otro];
        Entregar(resumen: true, origenes: [_centro, otro]);
        Entregar(centro: otro, origenes: [otro]);
        _datos.AlLeerLote = () => _datos.ClientesEmpresariales = [_centro];

        var pagina = await ConsultarAsync();

        _datos.CentrosConsultados.Should().Equal(otro, _centro);
        pagina.Elementos.Should().Equal(new AvisoInternoAlInicioDto(null, "Nave", Dia));
        pagina.TotalElementos.Should().Be(1);
    }

    [Fact]
    public async Task Un_fallo_comun_se_comunica_sin_reintentos_por_Centro()
    {
        Entregar();
        _datos.AlLeerLote = () => throw new InvalidOperationException();
        var pagina = await ConsultarAsync();
        pagina.Error.Should().BeTrue();
        pagina.LecturaIncompleta.Should().BeFalse();
        pagina.Elementos.Should().BeEmpty();
        _datos.LotesConsultados.Should().Be(1);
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

        (await LeerAsync()).Should().ContainSingle().Which.DiaPrevisto.Should().Be(Dia);
        _datos.CentrosConsultados.Should().Equal(_centro);
    }

    [Fact]
    public async Task Prioriza_vencidos_y_ordena_por_dia_antes_de_aplicar_el_limite()
    {
        _reloj.Hoy = Dia.AddDays(10);
        for (var dia = 0; dia <= 10; dia++)
            Entregar(dias: dia);

        Entregar(dias: 9, venceEn: 0);
        var pagina = await ConsultarAsync();
        pagina.HayMas.Should().BeTrue();
        pagina.TotalElementos.Should().Be(12);
        pagina.Elementos.Should().HaveCount(10);
        pagina.Elementos[0].Situacion.Should().Be(EstadoParaAvisoInbound.Vencido);
        pagina.Elementos.Skip(1).Select(f => f.DiaPrevisto).Should().Equal(Enumerable.Range(0, 9).Select(Dia.AddDays));
        _datos.CentrosConsultados.Should().Equal(_centro);
    }
}
