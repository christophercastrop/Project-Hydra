using CaeManager.Application.Auditoria;
using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.PendientesValidacion;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.PendientesValidacion;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;

namespace CaeManager.Application.Tests.Inbound.Caducidades;

public class HechosAvisosInboundTests
{
    private sealed class RelojFijo : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 13, 23, 30, 0, TimeSpan.Zero);
    }

    private static readonly DateTime Ahora = new RelojFijo().GetUtcNow().UtcDateTime;
    private static readonly DateOnly Hoy = DiaDeNegocio.De(Ahora);
    private readonly Guid _centro = Guid.NewGuid();
    private readonly Guid _contrato = Guid.NewGuid();
    private readonly ParticipacionContratoAcceso _participacion = ContratoAcceso.Crear(
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Hoy.AddMonths(-1), null, null).Participaciones.Single();
    private readonly Guid _tipo = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly Guid _origen = Guid.NewGuid();

    [Theory]
    [InlineData(TratamientoRequisitosReingreso.Conservar)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar)]
    [InlineData(TratamientoRequisitosReingreso.Limpiar)]
    public void La_subida_anterior_solo_genera_aviso_si_se_conserva(TratamientoRequisitosReingreso tratamiento)
    {
        var corte = Ahora.AddHours(-1);
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), _centro, Guid.NewGuid(), Hoy.AddMonths(-1), null, null);
        contrato.AnadirParticipacion(Guid.NewGuid(), Hoy.AddDays(-2));
        contrato.RetirarParticipacion(contrato.EmpresaContratistaId, Hoy.AddDays(-1), _usuario, Ahora.AddDays(-1));
        var nueva = contrato.AnadirParticipacion(contrato.EmpresaContratistaId, Hoy, tratamiento, _usuario, corte);
        var anterior = Evidencia(Hoy.AddDays(7), Ahora, subida: corte.AddDays(-2));
        var posterior = Evidencia(Hoy.AddDays(15), Ahora, subida: corte.AddMinutes(1));

        Hechos([anterior], participacion: nueva).Should().HaveCount(tratamiento == TratamientoRequisitosReingreso.Conservar ? 1 : 0);
        Hechos([anterior, posterior], participacion: nueva).Should().ContainSingle();
        var diferida = PendienteValidacionInbound.Indexar(new(_contrato, Guid.NewGuid()), null, _tipo, Ahora, corte);
        Hechos([], pendientes: [diferida], participacion: nueva).Should()
            .HaveCount(tratamiento == TratamientoRequisitosReingreso.Conservar ? 1 : 0);
        var reciente = PendienteValidacionInbound.Indexar(new(_contrato, Guid.NewGuid()), null, _tipo, Ahora, corte.AddSeconds(1));
        Hechos([], pendientes: [reciente], participacion: nueva).Should().ContainSingle();
    }

    [Fact]
    public void La_sustituta_aceptada_fija_el_aviso_de_Empresa_aunque_venza_antes()
    {
        var a = Evidencia(Hoy.AddMonths(9), Ahora.AddDays(-2));
        var b = Evidencia(Hoy.AddMonths(3), Ahora.AddDays(-1), anterior: a.Id);
        Hechos([a, b]).Should().Equal(Hechos([b]));
        Hechos([b]).Should().ContainSingle();
        b.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Ilegible", _usuario, Ahora);
        Hechos([b, a]).Should().Contain(Hechos([a]).Single());
        var c = Evidencia(Hoy.AddMonths(2), Ahora, anterior: b.Id);
        Hechos([a, b, c]).Should().Equal(Hechos([c]));
    }

    [Fact]
    public void Lo_aceptado_antes_de_pedir_un_documento_especifico_no_genera_aviso()
    {
        var anterior = Evidencia(Hoy.AddDays(7), Ahora.AddDays(-3));
        var posterior = Evidencia(Hoy.AddDays(15), Ahora.AddDays(-1));
        Hechos([anterior]).Should().ContainSingle("control: sin corte cuenta");

        Hechos([anterior], aceptadaDesde: Ahora.AddDays(-2)).Should().BeEmpty();
        Hechos([anterior, posterior], aceptadaDesde: Ahora.AddDays(-2)).Should().Equal(Hechos([posterior]));
    }

    [Fact]
    public void La_renovacion_cambia_la_clave_incluso_si_coincide_el_vencimiento()
    {
        var primera = Evidencia(Hoy.AddDays(7), Ahora.AddDays(-1));
        var renovada = Evidencia(Hoy.AddDays(7), Ahora);
        var anterior = Hechos([primera]).Single();
        var actual = Hechos([primera, renovada]).Single();
        actual.HechoId.Should().NotBe(anterior.HechoId);
        actual.Desde.Should().Be(Hoy);
        Hechos([renovada, primera]).Should().Equal(actual);
    }

    [Fact]
    public void El_mismo_vencimiento_conserva_la_clave_al_entrar_y_salir_de_tolerancia()
    {
        var evidencia = Evidencia(Hoy.AddDays(-2), Ahora.AddDays(-10));
        var ultimo = Hechos([evidencia]).Single();
        ultimo.Estado.Should().Be(EstadoParaAvisoInbound.EnTolerancia);
        ultimo.Desde.Should().Be(Hoy.AddDays(-1));
        ultimo.ToleranciaHasta.Should().Be(Hoy);
        var siguiente = Hechos([evidencia], ahora: Ahora.AddDays(1)).Single();
        siguiente.Estado.Should().Be(EstadoParaAvisoInbound.Vencido);
        siguiente.Desde.Should().Be(Hoy.AddDays(1));
        siguiente.ToleranciaHasta.Should().BeNull();
        var vigente = Hechos([evidencia], ahora: Ahora.AddDays(-2)).Single();
        vigente.Estado.Should().Be(EstadoParaAvisoInbound.Vigente);
        siguiente.HechoId.Should().Be(ultimo.HechoId).And.Be(vigente.HechoId);

        var grupo = Guid.NewGuid();
        var dia = Hoy.AddDays(-2);
        var cero = ReglaAvisoInbound.Propia(Guid.NewGuid(), "Vence", PautaAvisoInbound.Vencimiento(0), dia);
        AvisoProgramableInbound Evaluar(DateOnly hoy, HechoParaAvisoInbound hecho) =>
            AvisosInternosInbound.Evaluar(hoy, dia, grupo, [cero], hecho, true).Single();
        var programado = Evaluar(dia, vigente);
        Evaluar(Hoy, ultimo).Should().Be(programado);
        Evaluar(Hoy.AddDays(1), siguiente).Should().Be(programado);
    }

    [Fact]
    public void Deshacer_y_la_ventana_no_generan_rechazo_solo_el_veredicto_materializado()
    {
        var evidencia = Evidencia(Hoy, Ahora.AddHours(-2));
        evidencia.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Ilegible", _usuario, Ahora.AddMinutes(-1));
        VeredictoInbound Rechazo() => VeredictoInbound.Rechazar(
            new(_contrato, evidencia.TenantOrigenId, evidencia.DocumentoOrigenId, null, _tipo, evidencia.FechaEmision, Hoy),
            ViaVeredictoInbound.Manual, CausaRechazoEvidenciaInbound.Ilegible, "Ilegible", _usuario, Ahora.AddMinutes(-1));

        var deshecho = Rechazo();
        Hechos([evidencia], [deshecho]).Should().BeEmpty();
        deshecho.Deshacer(_usuario, deshecho.RegistradoEnUtc.AddSeconds(1));
        Hechos([evidencia], [deshecho]).Should().BeEmpty();
        var firme = Rechazo();
        firme.Materializar(evidencia.Id, Ahora);
        var hecho = Hechos([evidencia], [deshecho, firme]).Single();
        hecho.Estado.Should().Be(EstadoParaAvisoInbound.Rechazado);
        hecho.Desde.Should().Be(Hoy);
        hecho.Veredicto.Should().Be(EstadoVeredictoInbound.Materializado);
        Hechos([evidencia, Evidencia(Hoy.AddDays(30), Ahora)], [firme])
            .Should().OnlyContain(h => h.Estado == EstadoParaAvisoInbound.Vigente);
    }

    [Fact]
    public void Documento_nuevo_usa_el_instante_mas_tardio_entre_entrada_y_correspondencia_en_Madrid()
    {
        var entrada = Pendiente(null);
        var manana = Ahora.AddDays(1);
        HechoParaAvisoInbound Leer(DateTime fecha) => Hechos([], pendientes: [entrada], ahora: manana,
            fechasTipo: new Dictionary<Guid, DateTime?> { [entrada.Id] = fecha }).Single();
        Hechos([], pendientes: [entrada], fechasTipo: new Dictionary<Guid, DateTime?> { [entrada.Id] = null })
            .Should().BeEmpty();
        Leer(Ahora.AddDays(-1)).Desde.Should().Be(Hoy);
        var tardia = Leer(manana);
        tardia.Desde.Should().Be(Hoy.AddDays(1));
        var regla = ReglaAvisoInbound.Propia(Guid.NewGuid(), "Nuevo", PautaAvisoInbound.DocumentoNuevo(), Hoy);
        AvisosInternosInbound.Evaluar(tardia.Desde, tardia.Desde, Guid.NewGuid(), [regla], tardia, true)
            .Single().Clave.DiaPrevisto.Should().Be(tardia.Desde);
    }

    [Fact]
    public void Ni_salud_ni_Trabajadores_generan_claves_tampoco_para_el_resumen()
    {
        var pendiente = Pendiente(null);
        Hechos([Evidencia(Hoy, Ahora)], pendientes: [pendiente], salud: true).Should().BeEmpty();
        var trabajador = Guid.NewGuid();
        Hechos([Evidencia(Hoy, Ahora, trabajador)]).Should().BeEmpty();
        Hechos([], pendientes: [Pendiente(trabajador)]).Should().BeEmpty();
        Hechos([Evidencia(Hoy, Ahora), Evidencia(Hoy, Ahora, trabajador)]).Should().ContainSingle();
        var hecho = Hechos([], pendientes: [pendiente]).Single();
        hecho.Desde.Should().Be(Hoy);
        hecho.Estado.Should().Be(EstadoParaAvisoInbound.PendienteDeValidar);
        pendiente.Retirar(Ahora);
        Hechos([], pendientes: [pendiente]).Should().BeEmpty();
    }

    [Fact]
    public void La_repeticion_de_hoy_cuenta_desde_el_alta_del_Centro_la_activacion_y_la_reanudacion()
    {
        var pauta = PautaAvisoInbound.PorEstado(1, EstadoParaAvisoInbound.EnTolerancia);
        var regla = ReglaAvisoTenantInbound.Propia("Tolerancia", pauta, Hoy.AddDays(-7), true);
        var hecho = Hechos([Evidencia(Hoy.AddDays(-2), Ahora.AddDays(-4))]).Single();
        var grupo = Guid.NewGuid();
        IEnumerable<AvisoProgramableInbound> Evaluar() =>
            AvisosInternosInbound.Evaluar(Hoy, null, grupo, [regla.ParaMotor()], hecho, true);
        Evaluar().Should().ContainSingle();
        regla.EditarCentrosVisibles(false, [_centro], new HashSet<Guid> { _centro }, Hoy, true);
        Evaluar().Single().Clave.DiaPrevisto.Should().Be(Hoy);
        regla.CambiarEstado(false, Hoy);
        Evaluar().Should().BeEmpty();
        regla.CambiarEstado(true, Hoy);
        Evaluar().Single().Clave.DiaPrevisto.Should().Be(Hoy);
        regla = ReglaAvisoTenantInbound.Propia("Nueva", pauta, Hoy, true);
        Evaluar().Single().Clave.DiaPrevisto.Should().Be(Hoy);
    }

    [Fact]
    public void La_validacion_anterior_al_alta_cuenta_si_el_umbral_llega_despues()
    {
        var grupo = Guid.NewGuid();
        var regla = ReglaAvisoTenantInbound.Propia("Vence", PautaAvisoInbound.Vencimiento(7), Hoy, true);
        var hecho = Hechos([Evidencia(Hoy.AddDays(8), Ahora.AddDays(-20))]).Single();
        var manana = Hoy.AddDays(1);
        IEnumerable<AvisoProgramableInbound> Evaluar() =>
            AvisosInternosInbound.Evaluar(manana, Hoy.AddDays(-1), grupo, [regla.ParaMotor()], hecho, true);
        Evaluar().Single().Clave.DiaPrevisto.Should().Be(manana);
        regla.EditarCentrosVisibles(false, [_centro], new HashSet<Guid> { _centro }, manana, true);
        Evaluar().Single().Clave.DiaPrevisto.Should().Be(manana);
        hecho = hecho with { Vencimiento = Hoy.AddDays(7) };
        Evaluar().Should().BeEmpty();
        hecho = hecho with { Vencimiento = Hoy.AddDays(6) };
        regla = ReglaAvisoTenantInbound.Propia("Nueva", PautaAvisoInbound.Vencimiento(7), Hoy, true);
        Evaluar().Should().BeEmpty();
    }

    [Fact]
    public void La_pasada_siguiente_incluye_la_subida_y_el_rechazo_materializado_despues_de_la_primera()
    {
        var grupo = Guid.NewGuid();
        var subida = ReglaAvisoInbound.Propia(Guid.NewGuid(), "Subida", PautaAvisoInbound.DocumentoNuevo(), Hoy);
        var rechazo = ReglaAvisoInbound.RechazoDeSerie(Guid.NewGuid(), Hoy);
        var evidencia = Evidencia(Hoy, Ahora.AddHours(-2));
        evidencia.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Ilegible", _usuario, Ahora.AddMinutes(-1));
        var firme = VeredictoInbound.Rechazar(
            new(_contrato, _origen, evidencia.DocumentoOrigenId, null, _tipo, evidencia.FechaEmision, Hoy),
            ViaVeredictoInbound.Manual, CausaRechazoEvidenciaInbound.Ilegible, "Ilegible", _usuario, Ahora.AddMinutes(-1));
        firme.Materializar(evidencia.Id, Ahora);
        var pendiente = Pendiente(null);
        ClaveAvisoInbound[] Evaluar(DateTime instante, DateOnly? ultima)
        {
            var hechos = Hechos([], pendientes: [pendiente], ahora: instante)
                .Concat(Hechos([evidencia], [firme], ahora: instante));
            return hechos.SelectMany(h => AvisosInternosInbound.Evaluar(DiaDeNegocio.De(instante), ultima, grupo,
                [subida, rechazo], h, true)).Select(a => a.Clave).ToArray();
        }

        Evaluar(Ahora.AddMinutes(-15), null).Should().BeEmpty();
        var claves = Evaluar(Ahora.AddDays(1), Hoy);
        claves.Select(c => c.ReglaId).Should().BeEquivalentTo(new[] { subida.Id, rechazo.Id });
        claves.Should().OnlyContain(c => c.DiaPrevisto == Hoy);
        Evaluar(Ahora, Hoy).Should().Equal(claves);
        Evaluar(Ahora.AddDays(2), Hoy.AddDays(1)).Should().BeEmpty();
    }

    [Fact]
    public void La_validacion_dentro_del_umbral_no_recupera_una_ola_anterior_a_la_validacion()
    {
        var grupo = Guid.NewGuid();
        var previsto = Hoy.AddDays(-2);
        var regla = ReglaAvisoInbound.Propia(Guid.NewGuid(), "Vence", PautaAvisoInbound.Vencimiento(7), previsto);
        var vence = Hoy.AddDays(5);
        var tarde = Hechos([Evidencia(vence, Ahora)]).Single();
        var aTiempo = Hechos([Evidencia(vence, Ahora.AddDays(-2))]).Single();

        AvisosInternosInbound.Evaluar(Hoy, previsto, grupo, [regla], tarde, true).Should().BeEmpty();
        AvisosInternosInbound.Evaluar(Hoy, previsto, grupo, [regla], aTiempo, true).Single().Clave.DiaPrevisto.Should().Be(previsto);
    }

    [Fact]
    public void El_resumen_conserva_el_vencimiento_en_tolerancia_y_vencido_pero_no_una_renovacion_posterior()
    {
        var regla = ReglaAvisoInbound.Propia(Guid.NewGuid(), "Resumen", PautaAvisoInbound.ResumenSemanal(Hoy.DayOfWeek), Hoy);
        var evidencia = Evidencia(Hoy, Ahora.AddDays(-1));
        var clave = AvisosInternosInbound.Evaluar(Hoy, null, Guid.NewGuid(), [regla], Hechos([evidencia]).Single(), true).Single().Clave;

        HechoParaAvisoInbound? Revalidar(int dias, EvidenciaInbound actual) =>
            AvisosInternosInbound.HechoVigente(Hoy.AddDays(dias), clave, null, [regla],
                Hechos([actual], ahora: Ahora.AddDays(dias)), true);

        Revalidar(1, evidencia)!.Estado.Should().Be(EstadoParaAvisoInbound.EnTolerancia);
        Revalidar(3, evidencia)!.Estado.Should().Be(EstadoParaAvisoInbound.Vencido);
        Revalidar(3, Evidencia(Hoy.AddDays(1), Ahora.AddDays(1))).Should().BeNull();
        Revalidar(3, Evidencia(Hoy.AddDays(90), Ahora.AddDays(1))).Should().BeNull();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void Al_programar_tarde_el_resumen_cuenta_la_validacion_previa_pero_no_la_renovacion_posterior(int dias)
    {
        var regla = ReglaAvisoInbound.Propia(Guid.NewGuid(), "Resumen", PautaAvisoInbound.ResumenSemanal(Hoy.DayOfWeek), Hoy);
        IEnumerable<AvisoProgramableInbound> Programar(EvidenciaInbound evidencia) =>
            AvisosInternosInbound.Evaluar(Hoy.AddDays(dias), Hoy.AddDays(-1), Guid.NewGuid(), [regla],
                Hechos([evidencia], ahora: Ahora.AddDays(dias)).Single(), true);

        Programar(Evidencia(Hoy, Ahora.AddDays(-1))).Single().Clave.DiaPrevisto.Should().Be(Hoy);
        Programar(Evidencia(Hoy.AddDays(1), Ahora.AddDays(1))).Should().BeEmpty();
    }

    [Fact]
    public void La_primera_pasada_solo_programa_hoy_y_C1_solo_gobierna_el_vencimiento()
    {
        var grupo = Guid.NewGuid();
        var hecho = Hechos([Evidencia(Hoy.AddDays(6), Ahora.AddDays(-3))]).Single();
        var regla = ReglaAvisoInbound.Propia(Guid.NewGuid(), "Vence", PautaAvisoInbound.Vencimiento(7), Hoy.AddDays(-5));
        var resumen = ReglaAvisoInbound.Propia(Guid.NewGuid(), "Resumen", PautaAvisoInbound.ResumenSemanal(Hoy.DayOfWeek),
            Hoy.AddDays(-5));
        AvisosInternosInbound.Evaluar(Hoy, null, grupo, [regla], hecho, true).Should().BeEmpty();
        var anterior = Hoy.AddDays(-2);
        AvisosInternosInbound.Evaluar(Hoy, anterior, grupo, [regla], hecho, true).Single()
            .Clave.DiaPrevisto.Should().Be(Hoy.AddDays(-1));
        AvisosInternosInbound.Evaluar(Hoy, anterior, grupo, [regla, resumen], hecho, false).Single()
            .Clave.ReglaId.Should().Be(resumen.Id);
    }

    [Fact]
    public async Task La_porteria_y_los_avisos_solo_leen_validaciones_de_las_evidencias_consultadas()
    {
        var datos = new DatosLote();
        var tenant = Guid.NewGuid();
        var centro = new CentroDeAvisosInbound(_centro, Guid.NewGuid());
        var contrato = ContratoAcceso.Crear(centro.ClienteEmpresarialId, _centro, Guid.NewGuid(), Hoy.AddMonths(-2), null, null);
        TenantDeEntidad.Fijar(contrato, tenant);
        contrato.VincularTenantContratista(_origen);
        datos.ListaContratos.Add(contrato);
        var seguro = new TipoDocumento("Seguro", 12, true, 1, AmbitoAplicacion.Empresa,
            sensibilidad: SensibilidadDocumental.SinDatosPersonales);
        seguro.EstablecerGrupo(GrupoTipoDocumento.SegurosYMutua);
        var formacion = new TipoDocumento("Formación", 12, true, 2, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        formacion.EstablecerGrupo(GrupoTipoDocumento.FormacionPrl);
        datos.Tipos.AddRange([seguro, formacion]);
        var plantilla = PlantillaRequisitos.ParaCentro(_centro);
        foreach (var tipo in datos.Tipos)
            plantilla.AnadirRequisito(tipo, null, new AtributosRequisito(
                OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, null,
                DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.EspecificoCentro));
        datos.Plantillas.Add(plantilla);
        var trabajador = Guid.NewGuid();
        var empresa = Materializar(seguro, null);
        var propia = Materializar(formacion, trabajador);
        var otra = Materializar(formacion, Guid.NewGuid());
        var evaluador = new EvaluadorAptitudInbound(datos, datos, datos, datos, new AlcanceDatosServiceFalso());

        await evaluador.EvaluarAsync(_centro, null, CancellationToken.None, dia: Hoy);
        datos.ValidacionesLeidas.Should().BeEquivalentTo(new[] { empresa, propia, otra });
        datos.ValidacionesLeidas.Clear();
        await evaluador.EvaluarAsync(_centro, trabajador, CancellationToken.None,
            AlcanceEvaluacionAptitud.CentroAsignadoALaPorteria, Hoy);
        datos.ValidacionesLeidas.Should().BeEquivalentTo(new[] { empresa, propia });
        datos.ValidacionesLeidas.Clear();
        await HechosAvisosInbound.LeerLoteAsync(datos, tenant, [centro], Ahora.AddSeconds(3), CancellationToken.None);
        datos.ValidacionesLeidas.Should().Equal(empresa);

        Guid Materializar(TipoDocumento tipo, Guid? sujeto)
        {
            var documento = Guid.NewGuid();
            var huella = new string('a', 64);
            var veredicto = VeredictoInbound.Validar(
                new(contrato.Id, _origen, documento, huella, tipo.Id, Hoy.AddMonths(-1), Hoy.AddDays(7)),
                ViaVeredictoInbound.Manual, _usuario, Ahora.AddSeconds(-20));
            datos.Decisiones.Add(veredicto);
            var evidencia = EvidenciaInbound.Registrar(new(contrato.Id, _origen, documento, Guid.NewGuid()), tipo.Id,
                new(sujeto, "Sujeto de prueba", null), Hoy.AddMonths(-1), Hoy.AddDays(7), false, null,
                new("copia.pdf", huella), _usuario, Ahora, Ahora.AddDays(-1), veredictoPrevio: veredicto);
            datos.EvidenciasDeEmpresa.Add(evidencia);
            return evidencia.Id;
        }
    }

    [Theory]
    [InlineData("plantilla", -10, false)]
    [InlineData("incluir", -10, false)]
    [InlineData("equivalente", -10, false)]
    [InlineData("plantilla", -20, true)]
    [InlineData("general", -10, true)]
    [InlineData("revalidada", -10, true)]
    public async Task El_corte_especifico_compara_la_decision_aunque_el_alta_se_haga_visible_despues_de_materializar(
        string caso, int segundosDelAlta, bool acredita)
    {
        var datos = new DatosLote();
        var tenant = Guid.NewGuid();
        var centro = new CentroDeAvisosInbound(_centro, Guid.NewGuid());
        var contrato = ContratoAcceso.Crear(centro.ClienteEmpresarialId, centro.CentroId, Guid.NewGuid(), Hoy.AddMonths(-2), null, null);
        TenantDeEntidad.Fijar(contrato, tenant);
        contrato.VincularTenantContratista(_origen);
        datos.ListaContratos.Add(contrato);
        var seguro = TipoSeguro("Seguro");
        var tipo = caso == "equivalente" ? TipoSeguro("Póliza equivalente") : seguro;
        var documento = Guid.NewGuid();
        var huella = new string('a', 64);
        var veredicto = VeredictoInbound.Validar(
            new(contrato.Id, _origen, documento, huella, tipo.Id, Hoy.AddMonths(-1), Hoy.AddDays(7)),
            ViaVeredictoInbound.Manual, _usuario, Ahora.AddSeconds(-20));
        datos.Decisiones.Add(veredicto);
        var evidencia = EvidenciaInbound.Registrar(new(contrato.Id, _origen, documento, Guid.NewGuid()), tipo.Id,
            new(null, "Empresa de prueba", null), Hoy.AddMonths(-1), Hoy.AddDays(7), false, null,
            new("copia.pdf", huella), _usuario, Ahora, Ahora.AddDays(-1), veredictoPrevio: veredicto);
        datos.EvidenciasDeEmpresa.Add(evidencia);

        // El alta concurrente se confirma después de la última comprobación del registro, con la fecha que ya tenía.
        var alta = Ahora.AddSeconds(segundosDelAlta);
        if (caso == "incluir")
        {
            var ajuste = AjusteRequisitoContrato.Incluir(contrato.Id, seguro,
                new(ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, TiposContratacion.Todos, false, null,
                    AmbitoDocumentoRequisito.EspecificoCentro), "Lo exige el Centro", _usuario, Hoy, null, Hoy);
            typeof(AjusteRequisitoContrato).GetProperty(nameof(ajuste.CreadoEnUtc))!.SetValue(ajuste, alta);
            datos.Ajustes.Add(ajuste);
        }
        else
        {
            var plantilla = PlantillaRequisitos.ParaCentro(centro.CentroId);
            var requisito = plantilla.AnadirRequisito(seguro, null, new AtributosRequisito(
                OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, null,
                DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
                caso == "general" ? AmbitoDocumentoRequisito.GeneralTec : AmbitoDocumentoRequisito.EspecificoCentro));
            typeof(RequisitoPlantilla).GetProperty(nameof(requisito.CreadoEnUtc))!.SetValue(requisito, alta);
            datos.Plantillas.Add(plantilla);
            if (caso == "equivalente")
                datos.Equivalencias.Add(EquivalenciaDocumental.Crear(tipo, requisito));
        }
        if (caso == "revalidada")
        {
            evidencia.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Ilegible", _usuario, Ahora.AddSeconds(1));
            evidencia.Validar(_usuario, Ahora.AddSeconds(2));
        }

        var exigencias = await ValoradorRequisitoInbound.ExigidosAsync(datos, datos, datos, null, [contrato], Hoy,
            ignorarInicioDelContrato: false, CancellationToken.None);
        var niveles = exigencias.De(contrato, EntidadRequisito.Empresa, null);
        var copia = EvidenciaValorable.DeEvidencia.Compile()(evidencia);
        var resultado = ValoradorRequisitoInbound.Evaluar(niveles, [copia], Hoy, SujetoDelRequisitoInbound.EmpresaContratista)
            .Single().Resultado;
        resultado.Estado.Should().Be(acredita ? EstadoAptitudInbound.Apto : EstadoAptitudInbound.NoApto);
        if (!acredita)
            resultado.Causa.Should().Be(CausaNoAptitudInbound.SinDocumentoValidado);
        var lote = await HechosAvisosInbound.LeerLoteAsync(datos, tenant, [centro], Ahora.AddSeconds(3), CancellationToken.None);
        lote[centro.CentroId].Should().HaveCount(acredita ? 1 : 0);

        TipoDocumento TipoSeguro(string nombre)
        {
            var creado = new TipoDocumento(nombre, 12, true, 1, AmbitoAplicacion.Empresa,
                sensibilidad: SensibilidadDocumental.SinDatosPersonales);
            creado.EstablecerGrupo(GrupoTipoDocumento.SegurosYMutua);
            datos.Tipos.Add(creado);
            return creado;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_lote_conserva_exactamente_los_hechos_por_Centro_con_contratos_concentrados_o_dispersos(bool dispersos)
    {
        var datos = new DatosLote();
        var tenant = Guid.NewGuid();
        var centros = Enumerable.Range(0, dispersos ? 3 : 1)
            .Select(_ => new CentroDeAvisosInbound(Guid.NewGuid(), Guid.NewGuid())).ToArray();
        var seguro = Tipo("Seguro");
        var poliza = Tipo("Póliza equivalente");
        datos.Tipos.AddRange([seguro, poliza]);
        foreach (var centro in centros)
        {
            var plantilla = PlantillaRequisitos.ParaCentro(centro.CentroId);
            var requisito = plantilla.AnadirRequisito(seguro, null, new AtributosRequisito(
                OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, null,
                DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
            datos.Plantillas.Add(plantilla);
            if (centro == centros[0])
                datos.Equivalencias.Add(EquivalenciaDocumental.Crear(poliza, requisito));
        }

        for (var i = 0; i < 3; i++)
        {
            var centro = centros[dispersos ? i : 0];
            var contrato = ContratoAcceso.Crear(centro.ClienteEmpresarialId, centro.CentroId, Guid.NewGuid(),
                Hoy.AddMonths(-2), null, null);
            TenantDeEntidad.Fijar(contrato, tenant);
            contrato.VincularTenantContratista(_origen);
            datos.ListaContratos.Add(contrato);
            if (i == 1)
            {
                var requisito = datos.Plantillas.Single(p => p.CentroId == centro.CentroId).Requisitos.Single();
                datos.Ajustes.Add(AjusteRequisitoContrato.Modificar(contrato.Id, requisito, seguro,
                    new(null, null, null, false), "Solo informativo", _usuario, Hoy, null, Hoy));
            }
            if (i == 2)
            {
                var otra = contrato.AnadirParticipacion(Guid.NewGuid(), Hoy.AddDays(-5));
                // La segunda vinculación solo se simula en memoria.
                var otroOrigen = Guid.NewGuid();
                typeof(ParticipacionContratoAcceso).GetProperty(nameof(ParticipacionContratoAcceso.TenantContratistaId))!
                    .SetValue(otra, otroOrigen);
                Acreditar(contrato, otroOrigen, seguro, 20);
            }
            Acreditar(contrato, _origen, i == 0 ? poliza : seguro, i + 1);
            datos.Pendientes.Add(PendienteValidacionInbound.Indexar(new(contrato.Id, Guid.NewGuid()), null, seguro.Id, Ahora, Ahora));
        }

        var lote = await HechosAvisosInbound.LeerLoteAsync(datos, tenant, centros, Ahora, CancellationToken.None);

        lote.Keys.Should().BeEquivalentTo(centros.Select(c => c.CentroId));
        foreach (var centro in centros)
            lote[centro.CentroId].Should().Equal(await LecturaAnteriorAsync(datos, centro));
        var hechos = lote.Values.SelectMany(h => h).ToList();
        hechos.Where(h => h.Estado == EstadoParaAvisoInbound.PendienteDeValidar).Should().HaveCount(2,
            "el contrato con dos Tenants TEC simulados solo atribuye la subida al vínculo que consta en el contrato");
        hechos.Where(h => h.Vencimiento.HasValue).Select(h => h.Vencimiento!.Value)
            .Should().BeEquivalentTo(new[] { Hoy.AddDays(1), Hoy.AddDays(3), Hoy.AddDays(20) });

        static TipoDocumento Tipo(string nombre)
        {
            var tipo = new TipoDocumento(nombre, 12, true, 1, AmbitoAplicacion.Empresa,
                sensibilidad: SensibilidadDocumental.SinDatosPersonales);
            tipo.EstablecerGrupo(GrupoTipoDocumento.SegurosYMutua);
            return tipo;
        }

        void Acreditar(ContratoAcceso contrato, Guid origen, TipoDocumento tipo, int dias) =>
            datos.EvidenciasDeEmpresa.Add(EvidenciaInbound.Registrar(new(contrato.Id, origen, Guid.NewGuid(), Guid.NewGuid()), tipo.Id,
                new(null, "Empresa de prueba", null), Hoy.AddMonths(-1), Hoy.AddDays(dias), false, null,
                new("copia.pdf", new string('a', 64)), _usuario, Ahora));
    }

    // Referencia para estos datos sin rechazos ni cambios de tipo. Reproduce la selección previa por Centro y Participación.
    private static async Task<List<HechoParaAvisoInbound>> LecturaAnteriorAsync(DatosLote datos, CentroDeAvisosInbound centro)
    {
        var contratos = await ValoradorRequisitoInbound.ContratosQueCuentanAsync(datos, centro.CentroId, Hoy, CancellationToken.None);
        var exigencias = await ValoradorRequisitoInbound.ExigidosAsync(datos, datos, datos, centro.CentroId,
            contratos, Hoy, false, CancellationToken.None);
        var hechos = new List<HechoParaAvisoInbound>();
        foreach (var contrato in contratos)
        {
            foreach (var participacion in contrato.Participaciones)
            {
                var propias = datos.EvidenciasDeEmpresa.Where(e => e.ContratoAccesoId == contrato.Id
                    && e.TenantOrigenId == participacion.TenantContratistaId).ToList();
                var subidas = datos.Pendientes.Where(p => participacion.TenantContratistaId == contrato.TenantContratistaId
                    && p.ContratoAccesoId == contrato.Id).ToList();
                foreach (var requisito in exigencias.De(contrato, EntidadRequisito.Empresa, null))
                    hechos.AddRange(HechosAvisosInbound.DeRequisito(centro.CentroId, contrato.Id, participacion,
                        requisito, propias, subidas, [], Ahora));
            }
        }
        return hechos;
    }

    private sealed class DatosLote : ContratosAccesoQueryContextFalso, IEvidenciasInboundQueryContext,
        IVeredictosInboundQueryContext, IPendientesValidacionInboundQueryContext, IPlantillasRequisitosQueryContext,
        ITiposDocumentoQueryContext, IAuditoriaQueryContext
    {
        public List<TipoDocumento> Tipos { get; } = [];
        public List<PlantillaRequisitos> Plantillas { get; } = [];
        public List<EquivalenciaDocumental> Equivalencias { get; } = [];
        public List<AjusteRequisitoContrato> Ajustes { get; } = [];
        public List<EvidenciaInbound> EvidenciasDeEmpresa { get; } = [];
        public List<PendienteValidacionInbound> Pendientes { get; } = [];
        private static IQueryable<T> Consulta<T>(IEnumerable<T> filas) => new TestAsyncQueryable<T>(filas.AsQueryable());
        public IQueryable<PlantillaRequisitos> PlantillasRequisitos => Consulta(Plantillas);
        public IQueryable<RequisitoPlantilla> RequisitosPlantilla => Consulta(Plantillas.SelectMany(p => p.Requisitos));
        public IQueryable<EquivalenciaDocumental> EquivalenciasDocumentales => Consulta(Equivalencias);
        public IQueryable<AjusteRequisitoContrato> AjustesRequisitoContrato => Consulta(Ajustes);
        public IQueryable<RevalidacionRequisitoInbound> RevalidacionesRequisito => Consulta(Array.Empty<RevalidacionRequisitoInbound>());
        public IQueryable<ExcepcionRequisito> ExcepcionesRequisito => Consulta<ExcepcionRequisito>([]);
        public IQueryable<TipoDocumento> TiposDocumento => Consulta(Tipos);
        public IQueryable<EvidenciaInbound> EvidenciasInbound => Consulta(EvidenciasDeEmpresa);
        public IQueryable<PendienteValidacionInbound> PendientesValidacionInbound => Consulta(Pendientes);
        public List<VeredictoInbound> Decisiones { get; } = [];
        public IQueryable<VeredictoInbound> VeredictosInbound => Consulta(Decisiones);
        public List<Guid> ValidacionesLeidas { get; } = [];
        public IQueryable<ValidacionMaterializadaInbound> ValidacionesMaterializadas(Guid[] contratos, Guid[]? evidencias = null)
        {
            var filas = ValidacionMaterializadaInbound.De(VeredictosInbound, contratos, evidencias).ToList();
            ValidacionesLeidas.AddRange(filas.Select(v => v.EvidenciaId));
            return Consulta(filas);
        }
        public IQueryable<RegistroAuditoria> RegistrosAuditoria => Consulta<RegistroAuditoria>([]);
        public IQueryable<Guid> TiposDocumentoArchivadosIds => throw new NotSupportedException();
        public IQueryable<TipoDocumentoCentro> TiposDocumentoCentros => throw new NotSupportedException();
        public IQueryable<TipoDocumentoAlias> TiposDocumentoAlias => throw new NotSupportedException();
        public IQueryable<ConfiguracionIaDocumentoCliente> ConfiguracionesIaDocumentoCliente => throw new NotSupportedException();
        public IQueryable<ToleranciaDocumentoClienteEmpresarial> ToleranciasDocumentoClienteEmpresarial => throw new NotSupportedException();
        public IQueryable<RegistroAccesoDocumentoSensible> RegistrosAccesoDocumentoSensible => throw new NotSupportedException();
    }

    private EvidenciaInbound Evidencia(DateOnly vence, DateTime validada, Guid? trabajador = null, DateTime? subida = null,
        Guid? anterior = null) =>
        EvidenciaInbound.Registrar(new(_contrato, _origen, Guid.NewGuid(), Guid.NewGuid()), _tipo,
            new(trabajador, "Sujeto de prueba", null), Hoy.AddMonths(-1), vence, false, null,
            new("copia.pdf", new string('a', 64)), _usuario, validada, subida, evidenciaAnteriorId: anterior);

    private PendienteValidacionInbound Pendiente(Guid? trabajador) =>
        PendienteValidacionInbound.Indexar(new(_contrato, Guid.NewGuid()), trabajador, _tipo, Ahora);

    private IEnumerable<HechoParaAvisoInbound> Hechos(IReadOnlyList<EvidenciaInbound> evidencias,
        IReadOnlyList<VeredictoInbound>? veredictos = null, IReadOnlyList<PendienteValidacionInbound>? pendientes = null,
        bool salud = false, DateTime? ahora = null, IReadOnlyDictionary<Guid, DateTime?>? fechasTipo = null, ParticipacionContratoAcceso? participacion = null,
        DateTime? aceptadaDesde = null)
    {
        var nivel = new NivelRequisitoExigido([new(ModoVigenciaRequisito.LaPoneElDocumento, null)],
            "Documento", 2, salud, new HashSet<Guid> { _tipo }, new HashSet<Guid>())
        { AceptadaDesdeUtc = aceptadaDesde };
        return HechosAvisosInbound.DeRequisito(_centro, _contrato, participacion ?? _participacion, new("Documento", _tipo, [nivel]),
            evidencias, pendientes ?? [], veredictos ?? [], ahora ?? Ahora, fechasTipo);
    }
}
