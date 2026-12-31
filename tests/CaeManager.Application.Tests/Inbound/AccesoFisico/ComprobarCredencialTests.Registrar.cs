using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Application.Inbound.AccesoFisico.Comprobar;
using CaeManager.Application.Inbound.AccesoFisico.Registrar;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

/// <summary>
/// Registrar entrada y salida (AF-06b) con las mismas piezas que la comprobación: el registro reevalúa la credencial en el
/// servidor con el mismo cálculo (ComprobadorCredencialEnCentro). La entrada exige Autorizado o en tolerancia y guarda el
/// veredicto; la salida se admite aunque ya no esté autorizado (D-4), pero no sin una entrada abierta. La misma clave devuelve
/// lo ya registrado sin otra fila; el 23505 de dos llamadas a la vez lo prueba RegistrarAccesoBajoRuntimeTests.
/// </summary>
public partial class ComprobarCredencialTests
{
    private readonly RegistrosFalsos _registros = new();

    // ---------------------------------------------------------------- Entrada

    [Fact]
    public async Task La_entrada_autorizada_se_registra_con_el_veredicto_el_lugar_del_contrato_y_la_hora_del_servidor()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var clave = Guid.NewGuid();

        var resultado = await Entrar(Token(), clave);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(new RegistroAccesoDto(
            _registros.Filas.Single().Id, TipoRegistroAcceso.Entrada, VeredictoRegistroAcceso.Autorizado, Ahora.UtcDateTime, false));
        var fila = _registros.Filas.Single();
        (fila.CentroId, fila.ContratoAccesoId, fila.EmpresaContratistaId).Should().Be((_centro, _contrato.Id, _contrato.EmpresaContratistaId));
        (fila.CredencialId, fila.TenantOrigenId, fila.TrabajadorOrigenId).Should().Be((_credencial.Id, _tenantContratista, _trabajador));
        (fila.RegistradoPorUsuarioId, fila.PuntoDeAccesoId, fila.ClaveIdempotencia).Should().Be(((Guid?)_portero, (Guid?)null, clave));
        (fila.OcurridoEnUtc, fila.RegistradoEnUtc).Should().Be((Ahora.UtcDateTime, Ahora.UtcDateTime));
    }

    [Fact]
    public async Task La_entrada_en_tolerancia_se_registra_con_su_veredicto()
    {
        Dar(_formacion, new DateOnly(2025, 11, 10));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);

        (await Entrar(Token())).Valor.Veredicto.Should().Be(VeredictoRegistroAcceso.AutorizadoEnTolerancia);
    }

    [Theory]
    [InlineData("requisito vencido")]
    [InlineData("sin evidencias")]
    public async Task La_entrada_no_autorizada_se_rechaza_sin_fila(string caso)
    {
        if (caso == "requisito vencido")
        {
            Dar(_formacion, new DateOnly(2025, 10, 1));
            Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        }

        var resultado = await Entrar(Token());

        resultado.Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada);
        _registros.Filas.Should().BeEmpty();
    }

    [Theory]
    [InlineData("vigente")]
    [InlineData("suspendido")]
    [InlineData("finalizado")]
    [InlineData("no empezado")]
    [InlineData("sin asignación confirmada")]
    public async Task La_porteria_registra_la_entrada_por_el_contrato_en_regla_aunque_haya_otro_sin_documentos(string segundo)
    {
        EnRegla();
        var otro = ContratoAcceso.Crear(_cliente, _centro, _contrato.EmpresaContratistaId,
            segundo == "no empezado" ? new DateOnly(2026, 12, 1) : new DateOnly(2026, 2, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        if (segundo == "suspendido")
            otro.Suspender();
        else if (segundo == "finalizado")
            otro.Finalizar(new DateOnly(2026, 6, 30));
        _contratos.ListaContratos.Add(otro);
        _contratos.SembrarAsignacion(otro, _tenantContratista, _trabajador, segundo == "sin asignación confirmada"
            ? EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar : EstadoAsignacionTrabajadorContrato.Confirmada);

        var dto = await ComprobarOk(Token());
        var entrada = await Entrar(Token());

        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.Autorizado);
        dto.OtroContratoSinCompletar.Should().Be(segundo == "vigente", "solo cuentan los contratos de hoy con su asignación confirmada");
        entrada.EsExitoso.Should().BeTrue();
        _registros.Filas.Should().ContainSingle().Which.ContratoAccesoId.Should().Be(_contrato.Id);
    }

    [Theory]
    [InlineData(true, false, ResultadoComprobacionCredencial.Autorizado)]
    [InlineData(false, true, ResultadoComprobacionCredencial.Autorizado)]
    [InlineData(true, true, ResultadoComprobacionCredencial.Autorizado)]
    [InlineData(false, false, ResultadoComprobacionCredencial.NoAutorizado)]
    public async Task La_porteria_y_el_Gestor_CAE_con_cartera_acotada_obtienen_el_mismo_resultado_con_varios_contratos(
        bool primeroEnRegla, bool segundoEnRegla, ResultadoComprobacionCredencial esperado)
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        if (primeroEnRegla)
            Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var otro = ContratoAcceso.Crear(_cliente, _centro, _contrato.EmpresaContratistaId, new DateOnly(2026, 2, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        _contratos.SembrarAsignacion(otro, _tenantContratista, _trabajador);
        if (segundoEnRegla)
        {
            Dar(_formacion, new DateOnly(2026, 6, 1), contrato: otro);
            Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto, contrato: otro);
        }

        var porteria = await ComprobarOk(Token());
        var gestor = await ComprobarOk(Token(), ConPuerta(CapacidadInbound.ControlarAcceso, CapacidadInbound.ValidarInbound),
            usuario: Guid.NewGuid(), alcance: GestorConCartera());

        gestor.ProyeccionCompleta.Should().BeTrue();
        (porteria.Resultado, gestor.Resultado).Should().Be((esperado, esperado));
    }

    [Fact]
    public async Task El_cierre_no_inventa_salida_y_el_mismo_carne_admite_otro_contrato_apto_por_si_solo()
    {
        EnRegla();
        var token = Token();
        var entrada = (await Entrar(token)).Valor;
        var otro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 2, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto, contrato: otro);
        _contrato.Finalizar(Hoy.AddDays(-1), Hoy);
        _registros.Filas.Should().ContainSingle();
        (await Salir(token, entrada: entrada.RegistroId)).EsExitoso.Should().BeTrue();
        (await Entrar(token)).Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada);
        Dar(_formacion, new DateOnly(2026, 6, 1), contrato: otro);
        (await Entrar(token)).EsExitoso.Should().BeTrue();
        _registros.Filas.Select(r => r.ContratoAccesoId).Should().Equal(_contrato.Id, _contrato.Id, otro.Id);
    }

    [Fact]
    public async Task El_mismo_dia_cada_entrada_queda_en_el_contrato_que_la_autoriza()
    {
        EnRegla();
        var otro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 2, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto, contrato: otro);
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        _contrato.Suspender();
        (await Salir(Token())).EsExitoso.Should().BeTrue("la salida cierra la entrada aunque su contrato ya no cuente");

        (await Entrar(Token())).Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada, "lo del contrato suspendido no completa el otro");
        Dar(_formacion, new DateOnly(2026, 6, 1), contrato: otro);
        (await Entrar(Token())).EsExitoso.Should().BeTrue();

        _registros.Filas.Select(f => (f.Tipo, f.ContratoAccesoId, f.EmpresaContratistaId)).Should().BeEquivalentTo(new[]
        {
            (TipoRegistroAcceso.Entrada, _contrato.Id, _contrato.EmpresaContratistaId),
            (TipoRegistroAcceso.Salida, _contrato.Id, _contrato.EmpresaContratistaId),
            (TipoRegistroAcceso.Entrada, otro.Id, otro.EmpresaContratistaId),
        });
    }

    [Fact]
    public async Task La_entrada_coteja_la_identidad_acreditada_en_el_contrato_que_la_autoriza()
    {
        EnRegla();
        var otro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 2, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto, contrato: otro); // el más reciente, a medias

        (await Entrar(Token())).EsExitoso.Should().BeTrue();

        _contratos.EvidenciasCotejadasAlGuardar.Should().NotBeEmpty().And.OnlyContain(id => _evidencias.Single(e => e.Id == id).ContratoAccesoId == _contrato.Id);
    }

    [Theory]
    [InlineData(ConclusionAptitud.Apto, true)]
    [InlineData(ConclusionAptitud.NoApto, false)]
    public async Task La_entrada_mira_el_certificado_del_Centro_aunque_el_contrato_que_cuenta_no_lo_pida(ConclusionAptitud conclusion, bool entra)
    {
        _plantillas.Plantillas.Clear();
        Dar(_formacion, new DateOnly(2026, 6, 1));
        var suspendido = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
        suspendido.VincularTenantContratista(_tenantContratista);
        suspendido.Suspender();
        _contratos.ListaContratos.Add(suspendido);
        Dar(_aptitud, new DateOnly(2026, 9, 1), conclusion, contrato: suspendido);

        var (_, completa, porteria) = await Proyecciones();

        completa.Resultado.Should().Be(entra ? ResultadoComprobacionCredencial.Autorizado : ResultadoComprobacionCredencial.NoAutorizado);
        porteria.Resultado.Should().Be(completa.Resultado);
        if (!entra)
            porteria.RequisitosPendientes.Should().Equal(new RequisitoPendienteDto(null, null, null, null, ConsulteACoordinacion: true));
        (await Entrar(Token())).EsExitoso.Should().Be(entra);
        _registros.Filas.Should().HaveCount(entra ? 1 : 0);
    }

    [Theory]
    [InlineData("sin nada", true)]
    [InlineData("a medias", true)]
    [InlineData("en regla", false)]
    [InlineData("sin asignar", false)]
    public async Task Dice_que_hay_otro_contrato_sin_completar_sin_decir_que_falta(string caso, bool esperado)
    {
        EnRegla();
        var otro = ContratoAcceso.Crear(_cliente, _centro, _contrato.EmpresaContratistaId, new DateOnly(2026, 2, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        if (caso != "sin asignar")
            _contratos.SembrarAsignacion(otro, _tenantContratista, _trabajador);
        if (caso is "a medias" or "en regla")
            Dar(_formacion, new DateOnly(2026, 6, 1), contrato: otro);
        if (caso == "en regla")
            Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto, contrato: otro);

        var (_, completa, porteria) = await Proyecciones();

        foreach (var dto in new[] { porteria, completa })
        {
            dto.Resultado.Should().Be(ResultadoComprobacionCredencial.Autorizado);
            dto.OtroContratoSinCompletar.Should().Be(esperado);
            dto.RequisitosPendientes.Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Quien_no_puede_entrar_no_recibe_el_aviso_de_otro_contrato(bool conNoAptoVigente)
    {
        if (conNoAptoVigente)
            EnRegla();
        else
            Dar(_formacion, new DateOnly(2026, 6, 1));
        var otro = ContratoAcceso.Crear(_cliente, _centro, _contrato.EmpresaContratistaId, new DateOnly(2026, 2, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        _contratos.SembrarAsignacion(otro, _tenantContratista, _trabajador);

        if (conNoAptoVigente)
            Dar(_aptitud, new DateOnly(2026, 11, 16), ConclusionAptitud.NoApto, contrato: otro);

        var (_, completa, porteria) = await Proyecciones();

        foreach (var dto in new[] { porteria, completa })
            (dto.Resultado, dto.OtroContratoSinCompletar).Should().Be((ResultadoComprobacionCredencial.NoAutorizado, false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_la_credencial_requiere_reemision_se_dice_aunque_el_estado_salga_de_otro_contrato_asignado(bool otroEnRegla)
    {
        EnRegla();
        var otro = ContratoAcceso.Crear(_cliente, _centro, _contrato.EmpresaContratistaId, new DateOnly(2026, 2, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        _contratos.SembrarAsignacion(otro, _tenantContratista, _trabajador);
        if (otroEnRegla)
        {
            Dar(_formacion, new DateOnly(2026, 6, 1), contrato: otro);
            Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto, contrato: otro);
        }
        _contratos.DocumentosActuales[(_tenantContratista, _trabajador)] = "87654321X";

        (await Entrar(Token())).Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada);
        (await Proyecciones()).Completa.RequiereReemision.Should().BeTrue();
    }

    [Fact]
    public async Task Una_asignacion_individual_rechazada_no_autoriza_una_entrada_con_evidencias_validas()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        _contratos.AsignacionesIndividuales.Clear();
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, _trabajador, EstadoAsignacionTrabajadorContrato.Rechazada);

        (await Entrar(Token())).Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada);
        _registros.Filas.Should().BeEmpty();
    }

    [Fact]
    public async Task Retirar_la_asignacion_individual_corta_la_entrada_y_permite_la_salida_de_la_entrada_abierta()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var token = Token();
        (await Entrar(token)).EsExitoso.Should().BeTrue();
        var entrada = _registros.Filas.Single();

        _contratos.AsignacionesIndividuales.Single().Retirar(_portero, Ahora.UtcDateTime);
        (await Salir(token)).Valor.Veredicto.Should().Be(VeredictoRegistroAcceso.NoAutorizado);
        var salida = _registros.Filas[^1];
        (salida.Tipo, salida.ParticipacionContratoAccesoId).Should().Be((TipoRegistroAcceso.Salida, entrada.ParticipacionContratoAccesoId));

        (await Entrar(token)).Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada);
        _registros.Filas.Should().HaveCount(2);
    }

    [Fact]
    public async Task Con_una_credencial_que_no_vale_no_se_registra_nada()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);

        (await Entrar("v1.k1.alterado")).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);
        (await Salir("v1.k1.alterado")).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);
        _registros.Filas.Should().BeEmpty();
    }

    // ---------------------------------------------------------------- Salida

    [Fact]
    public async Task La_salida_se_admite_aunque_ya_no_este_autorizado_y_cierra_la_entrada_en_su_lugar()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        _evidencias.Clear(); // durante la jornada deja de estar autorizado

        var resultado = await Salir(Token());

        resultado.Valor.Tipo.Should().Be(TipoRegistroAcceso.Salida);
        resultado.Valor.Veredicto.Should().Be(VeredictoRegistroAcceso.NoAutorizado, "D-4: la salida se registra siempre");
        var salida = _registros.Filas[^1];
        (salida.ContratoAccesoId, salida.EmpresaContratistaId).Should().Be((_contrato.Id, _contrato.EmpresaContratistaId));
    }

    // ---------------------------------------------------------------- Serialización, Centro activo e instante único

    // Hallazgo 5 de la auditoría de portería: dos puestos leían la misma entrada abierta y cada uno guardaba su salida, y la hora
    // se tomaba antes de leer la última fila. El cerrojo es el del Trabajador en el Centro y va dentro de la transacción, antes
    // de leer la última fila; la hora, después.
    [Fact]
    public async Task La_salida_toma_el_cerrojo_del_Trabajador_en_el_Centro_en_la_transaccion_y_la_hora_despues_de_la_ultima_fila()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        _registros.Traza.Clear();

        (await Salir(Token())).EsExitoso.Should().BeTrue();

        var cerrojo = $"cerrojo:{_credencial.TenantId}:{_centro}:{_tenantContratista}:{_trabajador}";
        _registros.Traza.Should().ContainSingle(t => t == cerrojo);
        _registros.Traza.Should().NotContain($"vigencia:{_centro}");
        _registros.Traza.Should().ContainInOrder($"lee:{_credencial.Id}", "abre", cerrojo,
            $"usuario:{_credencial.TenantId}:{_portero}", "clave", $"credencial:{_credencial.TenantId}:{_credencial.Id}",
            "ultimo", "hora", $"lee:{_credencial.Id}", "evalua", "guarda", "confirma");
        _registros.Traza.Count(t => t == "hora").Should().Be(1, "un único instante fecha la salida y da el día de la comprobación");
    }

    [Fact]
    public async Task La_entrada_tambien_se_serializa_y_toma_la_hora_dentro_del_cerrojo()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);

        (await Entrar(Token())).EsExitoso.Should().BeTrue();

        var cerrojo = $"cerrojo:{_credencial.TenantId}:{_centro}:{_tenantContratista}:{_trabajador}";
        _registros.Traza.Should().ContainSingle(t => t == cerrojo);
        _registros.Traza.Should().ContainInOrder($"lee:{_credencial.Id}", "abre", cerrojo,
            $"usuario:{_credencial.TenantId}:{_portero}", $"vigencia:{_centro}", "clave",
            $"credencial:{_credencial.TenantId}:{_credencial.Id}", "ultimo", "hora", $"lee:{_credencial.Id}",
            "evalua", "hora", "guarda", "hora", "confirma");
        _registros.Traza.Count(t => t == "hora").Should().Be(3);
    }

    [Theory]
    [InlineData(TipoRegistroAcceso.Entrada)]
    [InlineData(TipoRegistroAcceso.Salida)]
    public async Task Si_falta_la_fila_al_bloquear_la_credencial_no_evalua_ni_registra(TipoRegistroAcceso tipo)
    {
        EnRegla();
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        _registros.Traza.Clear();
        _registros.FaltaCredencial = true;

        var resultado = tipo == TipoRegistroAcceso.Salida ? await Salir(Token()) : await Entrar(Token());

        resultado.Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);
        _registros.Traza.Should().Contain("deshace").And.NotContain("evalua").And.NotContain("guarda");
        _registros.Filas.Should().ContainSingle();
    }

    [Fact]
    public async Task La_reentrada_tras_una_salida_corregida_se_puede_cerrar_aunque_el_reloj_siga_atrasado()
    {
        EnRegla();
        var token = Token();
        Task<Result<RegistroAccesoDto>> SalirA(DateTimeOffset hora) =>
            Registrar(new RegistrarSalidaCommand(token, _centro, Guid.NewGuid(), EntradaAbierta()), null, null, null, hora);

        (await Entrar(token)).EsExitoso.Should().BeTrue();
        (await SalirA(Ahora.AddMinutes(-2))).Valor.HoraCorregida.Should().BeTrue();
        var horaReal = Ahora.AddMinutes(-1);
        var clave = Guid.NewGuid();
        var reentrada = (await Entrar(token, clave, horaDelServidor: horaReal)).Valor;
        reentrada.HoraCorregida.Should().BeTrue();
        reentrada.OcurridoEnUtc.Should().Be(Ahora.UtcDateTime.AddMicroseconds(1));
        _registros.Filas.Last().RegistradoEnUtc.Should().Be(horaReal.UtcDateTime);
        (await Entrar(token, clave)).Valor.Should().Be(reentrada with { YaRegistrado = true });

        var cierre = (await SalirA(horaReal.AddMinutes(-1))).Valor;
        cierre.OcurridoEnUtc.Should().Be(Ahora.UtcDateTime.AddMicroseconds(2));
        (await SalirA(Ahora)).Error.Should().Be(RegistroAccesoErrores.SinEntradaAbierta);
    }

    [Fact]
    public async Task Una_entrada_del_mismo_identificador_de_Trabajador_en_otro_Tenant_no_impide_entrar()
    {
        EnRegla();
        _registros.Filas.Add(RegistroAcceso.Registrar(TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb,
            new RegistroAcceso.LugarRegistroAcceso(_centro, Guid.NewGuid(), Guid.NewGuid()),
            new RegistroAcceso.Sujeto(Guid.NewGuid(), Guid.NewGuid(), _trabajador, "Otra persona"),
            VeredictoRegistroAcceso.Autorizado, Ahora.UtcDateTime.AddHours(-2), Ahora.UtcDateTime.AddHours(-2),
            _portero, null, Guid.NewGuid()));
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        _registros.Filas.Should().HaveCount(2);
    }

    [Fact]
    public async Task Otra_credencial_del_mismo_Trabajador_no_puede_abrir_una_segunda_entrada()
    {
        EnRegla();
        var abierta = EntradaYaRegistrada(_centro, Guid.NewGuid());
        _registros.Filas.Add(abierta);

        (await Entrar(Token())).Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada);
        _registros.Filas.Should().ContainSingle().Which.Should().BeSameAs(abierta);
    }

    [Fact]
    public async Task Una_clave_nueva_no_duplica_la_entrada_abierta_y_el_reintento_conserva_la_original()
    {
        EnRegla();
        var token = Token();
        var clave = Guid.NewGuid();
        var primera = (await Entrar(token, clave)).Valor;
        (await Entrar(token, horaDelServidor: Ahora.AddTicks(1))).Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada);
        (await Entrar(token, clave)).Valor.Should().Be(primera with { YaRegistrado = true });
        _registros.Filas.Should().ContainSingle();
        (await Salir(token)).EsExitoso.Should().BeTrue();
        (await Entrar(token)).EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Dos_entradas_historicas_en_el_mismo_microsegundo_se_conservan_y_la_salida_cierra_la_segunda()
    {
        EnRegla();
        var token = Token();
        (await Entrar(token)).EsExitoso.Should().BeTrue();
        var primera = _registros.Filas.Single();
        var segunda = RegistroAcceso.RegistrarEnPorteria(primera, TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb,
            new RegistroAcceso.LugarRegistroAcceso(_centro, _contrato.Id, _contrato.EmpresaContratistaId, primera.ParticipacionContratoAccesoId),
            new RegistroAcceso.Sujeto(_credencial.Id, _tenantContratista, _trabajador, primera.SujetoNombre),
            VeredictoRegistroAcceso.Autorizado, Ahora.UtcDateTime.AddTicks(1), _portero, Guid.NewGuid(), null);
        _registros.Filas.Add(segunda);
        segunda.OcurridoEnUtc.Should().Be(Ahora.UtcDateTime.AddMicroseconds(1));
        _registros.Filas.Should().HaveCount(2);
        (await Salir(token)).Valor.OcurridoEnUtc.Should().Be(Ahora.UtcDateTime.AddMicroseconds(2));
        (await Salir(token)).Error.Should().Be(RegistroAccesoErrores.SinEntradaAbierta);
    }

    // La autorización decidida antes del cerrojo no basta: si mientras se esperaba se retira la asignación del Centro a la
    // portería, el registro no se escribe. Ni la salida ni la entrada.
    [Theory]
    [InlineData(TipoRegistroAcceso.Salida)]
    [InlineData(TipoRegistroAcceso.Entrada)]
    public async Task Si_la_asignacion_de_la_porteria_se_retira_mientras_espera_el_cerrojo_no_registra(TipoRegistroAcceso tipo)
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        _registros.AlTomarElCerrojo = () => _asignaciones.Filas.Clear();

        var resultado = tipo == TipoRegistroAcceso.Salida ? await Salir(Token()) : await Entrar(Token());

        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _registros.Filas.Select(f => f.Tipo).Should().Equal(TipoRegistroAcceso.Entrada);
        _registros.Traza.Should().Contain("deshace");
    }

    [Fact]
    public async Task Si_el_Gestor_CAE_pierde_el_Centro_de_su_cartera_durante_la_espera_no_registra()
    {
        EnRegla();
        var centros = new List<Guid> { _centro };
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: centros);
        _registros.AlTomarElCerrojo = centros.Clear;

        var resultado = await Entrar(Token(), puerta: ConPuerta(CapacidadInbound.ControlarAcceso, CapacidadInbound.ValidarInbound),
            usuario: Guid.NewGuid(), alcance: cartera);

        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _registros.Traza.Should().Contain("deshace");
        _registros.Filas.Should().BeEmpty();
    }

    [Fact]
    public async Task La_aptitud_usa_la_proyeccion_decidida_bajo_el_cerrojo()
    {
        EnRegla();
        // La portería ve el Centro asignado. Al cambiar al papel de Gestor CAE ve el Centro, pero la
        // Asignación de Cartera no cubre al Cliente empresarial del contrato que acreditaba la aptitud.
        var capacidades = new[] { CapacidadInbound.ControlarAcceso, CapacidadInbound.LeerInbound };
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [_centro]);
        _registros.AlTomarElCerrojo = () => capacidades[1] = CapacidadInbound.ValidarInbound;

        var resultado = await Entrar(Token(), puerta: ConPuerta(capacidades), alcance: cartera);

        resultado.Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada);
        _registros.Filas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_baja_durante_la_espera_se_detecta_antes_de_evaluar_la_entrada(bool esperandoLaVigencia)
    {
        EnRegla();
        Action baja = () => _asignaciones.CentroEliminado = _centro;
        if (esperandoLaVigencia)
            _registros.AlTomarLaVigencia = baja;
        else
            _registros.AlTomarElCerrojo = baja;

        (await Entrar(Token())).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _registros.Traza.Should().Contain("deshace").And.NotContain("hora").And.NotContain("evalua").And.NotContain("guarda");
        _registros.Filas.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_la_credencial_desaparece_durante_la_espera_no_vale_la_lectura_previa()
    {
        EnRegla();
        _registros.AlTomarElCerrojo = _credenciales.Filas.Clear;

        (await Entrar(Token())).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);
        _registros.Traza.Should().Contain("deshace");
        _registros.Filas.Should().BeEmpty();
    }

    // Hallazgo 12: el QR vence el 17. A las 00:01 del 18 en Madrid (23:01 UTC) ya no vale, aunque otra lectura del día en el
    // mismo flujo diga aún 17; y a las 23:59 del 17 vale y la entrada queda fechada con ese mismo instante.
    [Fact]
    public async Task La_entrada_se_evalua_con_el_dia_del_mismo_instante_que_la_fecha()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var vence = new DateOnly(2026, 11, 17);
        var antesDeMedianoche = new DateTimeOffset(2026, 11, 17, 22, 59, 0, TimeSpan.Zero);
        var despuesDeMedianoche = new DateTimeOffset(2026, 11, 17, 23, 1, 0, TimeSpan.Zero);

        var tarde = await Entrar(Token(fechaMaxima: vence), horaDelServidor: despuesDeMedianoche, horaDelFlujo: antesDeMedianoche);
        tarde.Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);
        _registros.Filas.Should().BeEmpty();

        var aTiempo = await Entrar(Token(fechaMaxima: vence), horaDelServidor: antesDeMedianoche, horaDelFlujo: despuesDeMedianoche);
        aTiempo.EsExitoso.Should().BeTrue();
        aTiempo.Valor.OcurridoEnUtc.Should().Be(antesDeMedianoche.UtcDateTime);
    }

    // Hallazgo 12, en los contratos y las participaciones: la participación de su Empresa contratista se retira el 18, así que
    // ampara la entrada el 17 y no el 18. El token vale los dos días: solo decide el día con el que se evalúan el contrato y
    // la participación, que tiene que ser el del instante que fecha la fila y no el de otra lectura del reloj.
    [Fact]
    public async Task La_participacion_se_evalua_con_el_dia_del_mismo_instante_que_la_fecha()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var antesDeMedianoche = new DateTimeOffset(2026, 11, 17, 22, 59, 0, TimeSpan.Zero);
        var despuesDeMedianoche = new DateTimeOffset(2026, 11, 17, 23, 1, 0, TimeSpan.Zero);
        _contrato.AnadirParticipacion(Guid.NewGuid(), new DateOnly(2026, 6, 1));
        _contrato.RetirarParticipacion(
            _contrato.EmpresaContratistaId, new DateOnly(2026, 11, 18), Guid.NewGuid(), despuesDeMedianoche.UtcDateTime);

        var tarde = await Entrar(Token(), horaDelServidor: despuesDeMedianoche, horaDelFlujo: antesDeMedianoche);
        tarde.Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada, "el 18 la participación ya no ampara la entrada");
        _registros.Filas.Should().BeEmpty();

        var aTiempo = await Entrar(Token(), horaDelServidor: antesDeMedianoche, horaDelFlujo: despuesDeMedianoche);
        aTiempo.EsExitoso.Should().BeTrue("el 17 la participación aún ampara la entrada, aunque otra lectura del reloj diga 18");
        aTiempo.Valor.OcurridoEnUtc.Should().Be(antesDeMedianoche.UtcDateTime);
    }

    // ---------------------------------------------------------------- Participación (IN-44, parte 2c2)

    [Fact]
    public async Task La_entrada_cita_la_participacion_vigente_que_dio_la_aptitud_y_la_salida_la_de_su_entrada_aunque_ya_este_retirada()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        _contrato.AnadirParticipacion(Guid.NewGuid(), new DateOnly(2026, 6, 1));
        var suya = _contrato.Participaciones.Single(p => p.EmpresaContratistaId == _contrato.EmpresaContratistaId).Id;

        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        _registros.Filas.Single().ParticipacionContratoAccesoId.Should().Be(suya, "no la de la otra Empresa contratista del contrato");

        // Durante la jornada se retira su participación, con efecto hoy: ya no entraría, pero sale (D-4) y la salida no recalcula.
        _contrato.RetirarParticipacion(
            _contrato.EmpresaContratistaId, DateOnly.FromDateTime(Ahora.UtcDateTime), Guid.NewGuid(), Ahora.UtcDateTime);
        (await Entrar(Token())).Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada, "control: la participación ya no cuenta");

        (await Salir(Token())).EsExitoso.Should().BeTrue();
        var salida = _registros.Filas[^1];
        (salida.Tipo, salida.ParticipacionContratoAccesoId).Should().Be((TipoRegistroAcceso.Salida, (Guid?)suya));

        (await Entrar(Token())).Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada,
            "tras la salida, solo la retirada de la participación impide volver a entrar");
        _registros.Filas.Should().HaveCount(2);
    }

    [Fact]
    public async Task La_salida_con_el_token_caducado_no_tiene_aptitud_y_copia_la_participacion_de_su_entrada()
    {
        // DI-4 con la parte 2c2: con el token caducado no se evalúa la aptitud ni hay participación vigente que citar.
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        var deLaEntrada = _registros.Filas.Single().ParticipacionContratoAccesoId;
        deLaEntrada.Should().NotBeNull();

        (await Salir(Token(fechaMaxima: DateOnly.FromDateTime(Ahora.UtcDateTime).AddDays(-1)))).EsExitoso.Should().BeTrue();

        _registros.Filas[^1].ParticipacionContratoAccesoId.Should().Be(deLaEntrada);
    }

    [Fact]
    public async Task Si_la_base_rechaza_la_participacion_de_la_entrada_es_Entrada_no_autorizada_sin_fila()
    {
        // Defensa en profundidad: hoy la base no puede rechazar la participación vigente; si lo hiciera, el repositorio lo sube
        // como error de dominio y la entrada falla cerrada.
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        _registros.LaBaseRechazaLaParticipacion = true;

        (await Entrar(Token())).Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada);
        _registros.Filas.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_la_base_rechaza_la_participacion_de_una_salida_el_error_se_propaga()
    {
        // Sin camino hoy por el dominio (la entrada cita una participación ya empezada, que no se anula): no se disfraza de otro error.
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        _registros.LaBaseRechazaLaParticipacion = true;

        await FluentActions.Awaiting(() => Salir(Token())).Should().ThrowAsync<RegistroSinParticipacionException>();
        _registros.Filas.Select(f => f.Tipo).Should().Equal(TipoRegistroAcceso.Entrada);
    }

    // ---------------------------------------------------------------- Auditoría (O0-1)

    [Fact]
    public async Task La_entrada_y_la_salida_piden_su_accion_de_auditoria_con_quien_registra_y_el_nombre_enmascarado()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);

        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        (await Salir(Token())).EsExitoso.Should().BeTrue();

        _registros.Filas.Select(f => (AccionAlta(f), f.RegistradoPorUsuarioId)).Should().Equal(
            (CaeManager.Domain.Auditoria.RegistroAuditoria.AccionEntradaRegistrada, (Guid?)_portero),
            (CaeManager.Domain.Auditoria.RegistroAuditoria.AccionSalidaRegistrada, (Guid?)_portero));
        foreach (var fila in _registros.Filas)
            ((CaeManager.Domain.Auditoria.IPropiedadesSensiblesAuditoria)fila).PropiedadesSensiblesAuditoria.Should().Contain(
                nameof(RegistroAcceso.SujetoNombre), "el detalle de la fila de auditoría no lleva el nombre del Trabajador en claro");
    }

    private static string? AccionAlta(RegistroAcceso fila) => ((CaeManager.Domain.Auditoria.IAccionAuditoriaAlta)fila).AccionAuditoriaAlta;

    // La salida con el token caducado (DI-4, opción A) está en ComprobarCredencialTests.SalidaTokenCaducado.cs.

    [Fact]
    public async Task Si_la_baja_se_confirma_antes_del_guardado_se_deniega_la_entrada_sin_fila()
    {
        EnRegla();
        _registros.CentroDeBajaAlGuardar = true;

        (await Entrar(Token())).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _registros.Filas.Should().BeEmpty();
    }

    [Fact]
    public async Task Tras_la_baja_del_Centro_solo_se_puede_cerrar_la_entrada_abierta()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var token = Token();
        (await Entrar(token)).EsExitoso.Should().BeTrue();
        _asignaciones.CentroEliminado = _centro;

        (await Entrar(token)).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        var salida = await Salir(token);
        salida.EsExitoso.Should().BeTrue();
        salida.Valor.Veredicto.Should().Be(VeredictoRegistroAcceso.NoAutorizado);
        (await Salir(token)).Error.Should().Be(RegistroAccesoErrores.SinEntradaAbierta);
        _registros.Filas.Select(f => f.Tipo).Should().Equal(TipoRegistroAcceso.Entrada, TipoRegistroAcceso.Salida);
    }

    [Fact]
    public async Task No_hay_salida_sin_entrada_abierta()
    {
        (await Salir(Token())).Error.Should().Be(RegistroAccesoErrores.SinEntradaAbierta);

        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        await Entrar(Token());
        (await Salir(Token())).EsExitoso.Should().BeTrue();
        (await Salir(Token())).Error.Should().Be(RegistroAccesoErrores.SinEntradaAbierta, "la entrada ya se cerró");
        _registros.Filas.Select(f => f.Tipo).Should().Equal(TipoRegistroAcceso.Entrada, TipoRegistroAcceso.Salida);
    }

    // ---------------------------------------------------------------- Idempotencia

    [Fact]
    public async Task Repetir_la_clave_devuelve_lo_ya_registrado_sin_otra_fila_ni_volver_a_evaluar()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var clave = Guid.NewGuid();
        var primero = (await Entrar(Token(), clave)).Valor;
        _evidencias.Clear();
        var verificaciones = _firmante.Verificaciones;

        var repetido = await Entrar(Token(), clave);

        repetido.Valor.Should().Be(primero with { YaRegistrado = true },
            "lo ya registrado no se vuelve a evaluar: sin evidencias ya no sería apto, y devuelve la entrada autorizada");
        _registros.Filas.Should().ContainSingle();
        _firmante.Verificaciones.Should().Be(verificaciones + 1, "solo se lee la firma, para saber que es la misma credencial");
    }

    [Fact]
    public async Task Repetir_la_clave_con_el_token_ya_caducado_devuelve_lo_ya_registrado()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var clave = Guid.NewGuid();
        var primero = (await Entrar(Token(), clave)).Valor;

        var repetido = await Entrar(Token(fechaMaxima: DateOnly.FromDateTime(Ahora.UtcDateTime).AddDays(-1)), clave);

        repetido.Valor.Should().Be(primero with { YaRegistrado = true }, "la misma credencial firmada: es el mismo intento");
    }

    [Theory]
    [InlineData("otro tipo")]
    [InlineData("otro Centro")]
    [InlineData("otra persona")]
    [InlineData("otra credencial")]
    [InlineData("sin token")]
    public async Task La_clave_de_otro_evento_se_rechaza_sin_decir_nada_de_su_fila(string caso)
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var clave = Guid.NewGuid();
        await Entrar(Token(), clave);
        var otroCentro = Guid.NewGuid();
        var otraPersona = Guid.NewGuid();
        _asignaciones.Filas.Add(new CaeManager.Domain.Inbound.ControlAcceso.UsuarioControlAccesoCentro(_portero, otroCentro));
        _asignaciones.Filas.Add(new CaeManager.Domain.Inbound.ControlAcceso.UsuarioControlAccesoCentro(otraPersona, _centro));

        var resultado = caso switch
        {
            "otro tipo" => await Salir(Token(), clave),
            "otro Centro" => await Entrar(Token(otroCentro), clave, centro: otroCentro),
            "otra persona" => await Entrar(Token(), clave, usuario: otraPersona),
            // El mismo usuario de portería reutiliza la clave con la credencial de otro Trabajador: no se le confirma la entrada
            // de la primera fila sin evaluar la suya.
            "otra credencial" => await Entrar(_firmante.Firmar(new CredencialParaFirmar(
                Guid.NewGuid(), _credencial.Serie, [new CentroConFechaMaxima(_centro, FechaMaxima)])).Single(), clave),
            _ => await Entrar(null!, clave),
        };

        resultado.Error.Should().Be(RegistroAccesoErrores.ClaveYaUsada);
        _registros.Filas.Should().ContainSingle();
    }

    [Fact]
    public async Task Si_otra_llamada_con_la_misma_clave_gana_la_carrera_se_devuelve_su_fila()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var clave = Guid.NewGuid();
        _registros.GanaOtraLlamada = true;

        var resultado = await Entrar(Token(), clave);

        resultado.Valor.YaRegistrado.Should().BeTrue("el 23505 del índice único es idempotente, no un error para el cliente");
        resultado.Valor.RegistroId.Should().Be(_registros.Filas.Single().Id);
    }

    [Fact]
    public async Task Si_la_fila_ganadora_es_de_otra_credencial_la_clave_se_rechaza()
    {
        EnRegla();
        var clave = Guid.NewGuid();
        var otraCredencial = Guid.NewGuid();
        _registros.GanaOtraLlamada = true;
        _registros.CredencialGanadora = otraCredencial;

        var resultado = await Entrar(Token(), clave);

        resultado.Error.Should().Be(RegistroAccesoErrores.ClaveYaUsada);
        var ganadora = _registros.Filas.Should().ContainSingle().Which;
        (ganadora.ClaveIdempotencia, ganadora.CredencialId).Should().Be((clave, otraCredencial));
    }

    [Fact]
    public async Task Si_otra_salida_con_la_misma_clave_gana_la_carrera_se_devuelve_su_fila()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        var clave = Guid.NewGuid();
        _registros.GanaOtraLlamada = true;

        var resultado = await Salir(Token(), clave);

        resultado.Valor.YaRegistrado.Should().BeTrue();
        resultado.Valor.Tipo.Should().Be(TipoRegistroAcceso.Salida);
        resultado.Valor.RegistroId.Should().Be(_registros.Filas.Single(f => f.ClaveIdempotencia == clave).Id);
        _registros.Traza.Should().ContainInOrder("guarda", "deshace", "clave");
    }

    // ---------------------------------------------------------------- Autorización

    [Fact]
    public async Task Sin_ControlarAcceso_no_se_registra_ni_se_mira_el_token()
    {
        var resultado = await Entrar(Token(), puerta: ConPuerta(CapacidadInbound.LeerInbound));

        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _firmante.Verificaciones.Should().Be(0);
        _registros.Filas.Should().BeEmpty();
    }

    [Fact]
    public async Task La_porteria_no_registra_en_un_Centro_que_no_le_asignaron_ni_con_una_clave_ya_usada()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var clave = Guid.NewGuid();
        await Entrar(Token(), clave);
        var otroCentro = Guid.NewGuid();

        (await Entrar(Token(otroCentro), centro: otroCentro)).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        (await Salir(Token(otroCentro), clave, centro: otroCentro)).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad,
            "la clave no da acceso a lo ya registrado fuera del Centro asignado");
        _registros.Filas.Should().ContainSingle();
    }

    /// <summary>
    /// Las dos capas juntas, en el orden del pipeline: AutorizacionEscrituraBehavior deja pasar al rol ControlAcceso
    /// (IComandoDeControlAcceso) y el handler acota al Centro asignado. Fuera de él, la denegación es la de siempre
    /// (SinCapacidad, la misma que sin ControlarAcceso), sin mirar el token y sin fila; en su Centro, registra.
    /// La puerta Inbound de este test es un doble con ControlarAcceso fijado a mano: no prueba que el rol ControlAcceso
    /// reciba esa capacidad en la matriz real. Eso lo fija AutorizacionInboundTests (las filas de «ControlAcceso»: solo
    /// ControlarAcceso, sin LeerInbound, GestionarInbound ni ValidarInbound).
    /// </summary>
    [Fact]
    public async Task La_porteria_pasa_el_behavior_y_fuera_de_su_Centro_el_handler_la_deniega_sin_fila()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var otroCentro = Guid.NewGuid();

        (await TrasElBehavior(new RegistrarEntradaCommand(Token(otroCentro), otroCentro, Guid.NewGuid())))
            .Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        (await TrasElBehavior(new RegistrarSalidaCommand(Token(otroCentro), otroCentro, Guid.NewGuid(), Guid.NewGuid())))
            .Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _firmante.Verificaciones.Should().Be(0, "fuera del Centro asignado no se llega a mirar el token");
        _registros.Filas.Should().BeEmpty();

        // Control positivo: la misma composición registra en el Centro asignado.
        (await TrasElBehavior(new RegistrarEntradaCommand(Token(), _centro, Guid.NewGuid()))).EsExitoso.Should().BeTrue();
        _registros.Filas.Should().ContainSingle();
    }

    private Task<Result<RegistroAccesoDto>> TrasElBehavior<TComando>(TComando comando) where TComando : notnull, ICommand<RegistroAccesoDto>
    {
        // UsuarioActual resuelve el rol efectivo ControlAcceso.
        var behavior = new AutorizacionEscrituraBehavior<TComando, Result<RegistroAccesoDto>>(
            new UsuarioActual(_portero), new SinSesionPrivilegiadaFalsa(), new SinTenantFalso());
        return behavior.Handle(comando, _ => Registrar(comando, null, null, null), CancellationToken.None);
    }

    private sealed class SinSesionPrivilegiadaFalsa : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);
    }

    private sealed class SinTenantFalso : ITenantActual
    {
        public Guid? TenantId => null;
    }

    [Fact]
    public async Task El_Gestor_CAE_con_escritura_registra_en_un_Centro_de_su_cartera_y_no_fuera()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var gestor = ConPuerta(CapacidadInbound.ControlarAcceso, CapacidadInbound.ValidarInbound);

        (await Entrar(Token(), puerta: gestor, usuario: Guid.NewGuid())).EsExitoso.Should().BeTrue();
        (await Entrar(Token(), puerta: gestor, usuario: Guid.NewGuid(),
                alcance: new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [Guid.NewGuid()])))
            .Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
    }

    // ---------------------------------------------------------------- Validación

    [Fact]
    public void El_validador_exige_Centro_y_clave_y_la_coherencia_de_medio_y_fecha_de_datos()
    {
        var validador = new RegistrarEntradaCommandValidator();
        var fecha = Ahora.UtcDateTime.AddHours(-20);

        validador.Validate(new RegistrarEntradaCommand("t", _centro, Guid.NewGuid())).IsValid.Should().BeTrue();
        validador.Validate(new RegistrarEntradaCommand("t", _centro, Guid.NewGuid(), MedioRegistroAcceso.SinConexion, fecha)).IsValid.Should().BeTrue();
        foreach (var invalido in new[]
                 {
                     new RegistrarEntradaCommand(null, _centro, Guid.NewGuid()),
                     new RegistrarEntradaCommand("", _centro, Guid.NewGuid()),
                     new RegistrarEntradaCommand("t", Guid.Empty, Guid.NewGuid()),
                     new RegistrarEntradaCommand("t", _centro, Guid.Empty),
                     new RegistrarEntradaCommand("t", _centro, Guid.NewGuid(), (MedioRegistroAcceso)99),
                     new RegistrarEntradaCommand("t", _centro, Guid.NewGuid(), MedioRegistroAcceso.LectorTercero),
                     new RegistrarEntradaCommand("t", _centro, Guid.NewGuid(), MedioRegistroAcceso.SinConexion),
                     new RegistrarEntradaCommand("t", _centro, Guid.NewGuid(), MedioRegistroAcceso.PorteriaWeb, fecha),
                     new RegistrarEntradaCommand("t", _centro, Guid.NewGuid(), MedioRegistroAcceso.SinConexion,
                         DateTime.SpecifyKind(fecha, DateTimeKind.Unspecified)),
                 })
            validador.Validate(invalido).IsValid.Should().BeFalse(invalido.ToString());
        var deSalida = new RegistrarSalidaCommandValidator();
        deSalida.Validate(new RegistrarSalidaCommand("t", _centro, Guid.NewGuid(), Guid.NewGuid())).IsValid.Should().BeTrue();
        deSalida.Validate(new RegistrarSalidaCommand("t", _centro, Guid.NewGuid(), Guid.Empty)).IsValid.Should().BeFalse("la salida dice qué entrada cierra");
        deSalida.Validate(new RegistrarSalidaCommand("t", _centro, Guid.NewGuid(), Guid.NewGuid(), MedioRegistroAcceso.LectorTercero))
            .IsValid.Should().BeFalse("el lector de tercero registra por su propia vía (AF-13a)");
        deSalida.Validate(new RegistrarSalidaCommand("t", _centro, Guid.NewGuid(), Guid.NewGuid(), MedioRegistroAcceso.Manual))
            .IsValid.Should().BeFalse("la salida sin carné tiene su propia orden");
    }

    // ---------------------------------------------------------------- Montaje

    private Task<Result<RegistroAccesoDto>> Entrar(
        string token, Guid? clave = null, Puerta? puerta = null, Guid? centro = null, Guid? usuario = null, AlcanceDatosServiceFalso? alcance = null,
        DateTimeOffset? horaDelServidor = null, DateTimeOffset? horaDelFlujo = null) =>
        Registrar(new RegistrarEntradaCommand(token, centro ?? _centro, clave ?? Guid.NewGuid()), puerta, usuario, alcance,
            horaDelServidor, horaDelFlujo);

    private Task<Result<RegistroAccesoDto>> Salir(string token, Guid? clave = null, Guid? centro = null, Guid? entrada = null) =>
        Registrar(new RegistrarSalidaCommand(token, centro ?? _centro, clave ?? Guid.NewGuid(), entrada ?? EntradaAbierta(centro)), null, null, null);

    // La última entrada, abierta o ya cerrada: repetir una salida dice la misma. Sin ninguna, un Id cualquiera.
    private Guid EntradaAbierta(Guid? centro = null) => _registros.Filas.AsQueryable()
        .Where(f => f.CentroId == (centro ?? _centro) && f.Tipo == TipoRegistroAcceso.Entrada && f.TrabajadorOrigenId == _trabajador)
        .MasRecientesPrimero().FirstOrDefault()?.Id ?? Guid.NewGuid();

    // El reloj del flujo puede dar otro día que el instante del servidor con el que se fecha el registro.
    private async Task<Result<RegistroAccesoDto>> Registrar(
        object comando, Puerta? puerta, Guid? usuario, AlcanceDatosServiceFalso? alcance,
        DateTimeOffset? horaDelServidor = null, DateTimeOffset? horaDelFlujo = null)
    {
        puerta ??= ConPuerta(CapacidadInbound.ControlarAcceso);
        alcance ??= puerta.Concede(CapacidadInbound.ValidarInbound) ? GestorConCartera() : new AlcanceDatosServiceFalso(tieneAccesoTotal: false);
        var actual = new UsuarioActual(usuario ?? _portero);
        var reloj = new RelojQueAnota(horaDelServidor ?? Ahora, _registros.Traza);
        using var relojDelFlujo = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(horaDelFlujo ?? horaDelServidor ?? Ahora));
        var plantillas = _plantillasConsulta;
        var evidencias = new EvidenciasFalsas(_evidencias, _registros.Traza);
        return comando switch
        {
            RegistrarEntradaCommand entrada => await new RegistrarEntradaCommandHandler(
                    _firmante, _credenciales, _asignaciones, _contratos, evidencias, plantillas, _tipos,
                    alcance, actual, puerta, _registros, _registros, reloj)
                .Handle(entrada, CancellationToken.None),
            RegistrarSalidaCommand salida => await new RegistrarSalidaCommandHandler(
                    _firmante, _credenciales, _asignaciones, _contratos, evidencias, plantillas, _tipos,
                    alcance, actual, puerta, _registros, _registros, reloj)
                .Handle(salida, CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(comando)),
        };
    }

    /// <summary>
    /// La bitácora en memoria, con el índice único por clave; puede simular que otra llamada guardó antes. Es también la
    /// transacción del registro, para anotar en <see cref="Traza"/>, en orden, la transacción, el cerrojo, las lecturas, la hora
    /// (<see cref="RelojQueAnota"/>) y el guardado. El cerrojo fuera de la transacción lanza, como la implementación real.
    /// </summary>
    private sealed class RegistrosFalsos : IRegistroAccesoRepository, ITransaccionDeComando
    {
        public Func<Guid, bool> CoincideDocumento { get; set; } = _ => false;
        public Action? AlCotejarSalida { get; set; }

        public Task<bool> CoincideIdentidadDeSalidaAsync(Guid entradaId, Guid credencialId, int serie, bool bloquear, CancellationToken ct)
        {
            if (bloquear)
            {
                _enTransaccion.Should().BeTrue();
                AlCotejarSalida?.Invoke();
            }
            return Task.FromResult(CoincideDocumento(credencialId));
        }

        private RegistroAcceso? _pendiente;
        private bool _enTransaccion;

        public List<RegistroAcceso> Filas { get; } = [];
        public List<string> Traza { get; } = [];
        public bool GanaOtraLlamada { get; set; }
        public Guid? CredencialGanadora { get; set; }
        public bool LaBaseRechazaLaParticipacion { get; set; }
        public bool CentroDeBajaAlGuardar { get; set; }
        public bool FaltaCredencial { get; set; }

        /// <summary>Lo que cambia otra sesión mientras este registro esperaba al cerrojo.</summary>
        public Action? AlTomarElCerrojo { get; set; }

        /// <summary>Lo que confirma otra sesión mientras la entrada esperaba a la vigencia del Centro.</summary>
        public Action? AlTomarLaVigencia { get; set; }

        public async Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            Traza.Add("abre");
            _enTransaccion = true;
            try
            {
                // El registrador guarda lo último: un fallo de la operación nunca deja fila propia que deshacer.
                var resultado = await operacion(cancellationToken);
                Traza.Add(resultado.EsFallido ? "deshace" : "confirma");
                return resultado;
            }
            finally
            {
                _enTransaccion = false;
                _pendiente = null;
            }
        }

        public Task BloquearDelTrabajadorEnCentroAsync(
            Guid tenantTceId, Guid centroId, Guid tenantOrigenId, Guid trabajadorOrigenId, CancellationToken cancellationToken = default)
        {
            if (!_enTransaccion)
                throw new InvalidOperationException("El cerrojo solo dura lo que su transacción.");
            Traza.Add($"cerrojo:{tenantTceId}:{centroId}:{tenantOrigenId}:{trabajadorOrigenId}");
            AlTomarElCerrojo?.Invoke();
            return Task.CompletedTask;
        }

        public Task BloquearVigenciaDelCentroAsync(Guid centroId, CancellationToken cancellationToken = default)
        {
            Traza.Add($"vigencia:{centroId}");
            AlTomarLaVigencia?.Invoke();
            return Task.CompletedTask;
        }

        public Task<bool> BloquearCredencialAsync(Guid tenantTceId, Guid credencialId, CancellationToken cancellationToken = default)
        {
            Traza.Add($"credencial:{tenantTceId}:{credencialId}");
            return Task.FromResult(!FaltaCredencial);
        }

        public Task<RegistroAcceso?> ObtenerPorClaveAsync(Guid claveIdempotencia, CancellationToken cancellationToken = default)
        {
            Traza.Add("clave");
            return Task.FromResult(Filas.SingleOrDefault(f => f.ClaveIdempotencia == claveIdempotencia));
        }

        public Task<RegistroAcceso?> UltimoDelTrabajadorEnCentroAsync(
            Guid centroId, Guid tenantOrigenId, Guid trabajadorOrigenId, CancellationToken cancellationToken = default)
        {
            Traza.Add("ultimo");
            return Task.FromResult(Filas.AsQueryable()
                .Where(f => f.CentroId == centroId && f.TenantOrigenId == tenantOrigenId && f.TrabajadorOrigenId == trabajadorOrigenId)
                .MasRecientesPrimero().FirstOrDefault());
        }

        public Task<RegistroAcceso?> AnteriorDelTrabajadorEnCentroAsync(RegistroAcceso registro, CancellationToken cancellationToken = default) =>
            Task.FromResult(Filas.AsQueryable()
                .Where(f => f.CentroId == registro.CentroId && f.TenantOrigenId == registro.TenantOrigenId
                    && f.TrabajadorOrigenId == registro.TrabajadorOrigenId
                    && f.Id != registro.Id && f.OcurridoEnUtc <= registro.OcurridoEnUtc)
                .MasRecientesPrimero().FirstOrDefault());

        public void Agregar(RegistroAcceso registro) => _pendiente = registro;

        public Task<bool> GuardarAsync(CancellationToken cancellationToken = default)
        {
            Traza.Add("guarda");
            var pendiente = _pendiente ?? throw new InvalidOperationException("Nada que guardar.");
            _pendiente = null;
            if (CentroDeBajaAlGuardar)
                throw new EntradaEnCentroDeBajaException();
            if (LaBaseRechazaLaParticipacion)
                throw new RegistroSinParticipacionException(new InvalidOperationException("23503"));
            if (GanaOtraLlamada)
            {
                // La otra llamada guarda la misma clave, con la misma credencial salvo que el test indique otra.
                var sujeto = new RegistroAcceso.Sujeto(CredencialGanadora ?? pendiente.CredencialId,
                    pendiente.TenantOrigenId, pendiente.TrabajadorOrigenId, pendiente.SujetoNombre);
                Filas.Add(pendiente.Tipo == TipoRegistroAcceso.Salida
                    ? RegistroAcceso.RegistrarSalida(
                        Filas.Last(f => f.CentroId == pendiente.CentroId && f.TrabajadorOrigenId == pendiente.TrabajadorOrigenId),
                        pendiente.Medio, sujeto, pendiente.VeredictoAlRegistrar, pendiente.OcurridoEnUtc, pendiente.RegistradoEnUtc,
                        pendiente.RegistradoPorUsuarioId, null, pendiente.ClaveIdempotencia)
                    : RegistroAcceso.Registrar(pendiente.Tipo, pendiente.Medio,
                        new RegistroAcceso.LugarRegistroAcceso(
                            pendiente.CentroId, pendiente.ContratoAccesoId, pendiente.EmpresaContratistaId, pendiente.ParticipacionContratoAccesoId),
                        sujeto, pendiente.VeredictoAlRegistrar, pendiente.OcurridoEnUtc, pendiente.RegistradoEnUtc,
                        pendiente.RegistradoPorUsuarioId, null, pendiente.ClaveIdempotencia));
                return Task.FromResult(false);
            }

            if (Filas.Any(f => f.ClaveIdempotencia == pendiente.ClaveIdempotencia))
                return Task.FromResult(false);
            Filas.Add(pendiente);
            return Task.FromResult(true);
        }
    }

    /// <summary>La hora del servidor, que anota en la traza cuándo se pidió.</summary>
    private sealed class RelojQueAnota(DateTimeOffset ahora, List<string> traza) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            traza.Add("hora");
            return ahora;
        }
    }
}
