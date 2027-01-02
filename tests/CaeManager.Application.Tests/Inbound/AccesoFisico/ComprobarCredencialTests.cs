using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Comprobar;
using CaeManager.Application.Inbound.AccesoFisico.Registrar;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.PendientesValidacion;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.ControlAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.PendientesValidacion;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

/// <summary>
/// Comprobar la credencial QR en el Centro (AF-05b): las dos proyecciones (portería y Gestor CAE), la regla D-1 con el art. 9 RGPD
/// (un requisito de salud nunca da nombre, fecha ni estado a la portería, salvo el rótulo fijo del reconocimiento médico), la credencial no válida indistinguible, la denegación sin
/// capacidad o con un Centro no asignado, y que comprobar no escribe. La firma real (ECDSA) la cubre FirmanteCredencialAccesoTests;
/// aquí el firmante es un doble que solo reconoce los tokens que él mismo firmó. Datos ficticios: Logística Delta Sur S.A. (Tenant
/// TCE) y Montajes Moncayo S.L. (Tenant TEC).
/// </summary>
public partial class ComprobarCredencialTests
{
    // Miércoles 17/11/2026, 11:00 en Madrid (10:00 UTC).
    private static readonly DateTimeOffset Ahora = new(2026, 11, 17, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly FechaMaxima = new(2026, 12, 31);

    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Guid _centro = Guid.NewGuid();
    private readonly Guid _tenantContratista = Guid.NewGuid();
    private readonly Guid _portero = Guid.NewGuid();
    private readonly Guid _trabajador = Guid.NewGuid();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly PlantillaRequisitosRepositorioFalso _plantillas = new();
    private readonly PlantillasRequisitosQueryContextFalso _plantillasConsulta;
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly List<EvidenciaInbound> _evidencias = [];
    private readonly CredencialesFalsas _credenciales = new();
    private readonly AsignacionesFalsas _asignaciones = new();
    private readonly FirmanteFalso _firmante = new();
    private readonly TrazasFalsas _trazas = new();
    private readonly ContratoAcceso _contrato;
    private readonly IndiceFalso _indice = new();
    private readonly PlantillaRequisitos _delCentro;
    private readonly TipoDocumento _formacion;
    private readonly TipoDocumento _aptitud;
    private readonly CredencialAcceso _credencial;

    public ComprobarCredencialTests()
    {
        _plantillasConsulta = new PlantillasRequisitosQueryContextFalso(_plantillas);
        _registros.CoincideDocumento = id => _credenciales.Filas.Single(c => c.Id == id).SujetoDocumentoIdentidad
            == _contratos.DocumentosActuales[(_tenantContratista, _trabajador)];
        _credenciales.Traza = _registros.Traza;
        _asignaciones.Traza = _registros.Traza;
        var empresa = new Empresa("Montajes Moncayo S.L.");
        _empresas.ListaEmpresas.Add(empresa);
        _contrato = ContratoAcceso.Crear(_cliente, _centro, empresa.Id, new DateOnly(2026, 1, 1), null, null);
        _contrato.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(_contrato);

        _formacion = Tipo("Carné de operador de plataforma elevadora", GrupoTipoDocumento.HabilitacionesYOficios,
            SensibilidadDocumental.DatosPersonales);
        _aptitud = Tipo("Certificado de aptitud médica", GrupoTipoDocumento.VigilanciaDeLaSalud, SensibilidadDocumental.CategoriaEspecialSalud);
        _aptitud.EstablecerSoloConclusionAptitud(true);
        _delCentro = PlantillaRequisitos.ParaCentro(_centro);
        Requisito(_formacion, tolerancia: 15);
        Requisito(_aptitud);
        _plantillas.Plantillas.Add(_delCentro);

        _credencial = CredencialAcceso.Emitir(
            new CredencialAcceso.Sujeto(_tenantContratista, _trabajador, "Pilar Sanjuán Aznar", "12345678Z"), Guid.NewGuid(),
            Ahora.UtcDateTime.AddDays(-1), serieAnterior: null);
        _credenciales.Filas.Add(_credencial);
        _contratos.Credenciales = _credenciales.Filas;
        _contratos.Evidencias = _evidencias;
        _contratos.DocumentosActuales[(_tenantContratista, _trabajador)] = "12345678Z";
        _asignaciones.Filas.Add(new UsuarioControlAccesoCentro(_portero, _centro));
    }

    // ---------------------------------------------------------------- Proyección de portería

    [Theory]
    [InlineData(TratamientoRequisitosReingreso.Conservar, null, 1)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar, EstadoRequisitoPendiente.Rechazado, 1)]
    [InlineData(TratamientoRequisitosReingreso.Limpiar, EstadoRequisitoPendiente.PendienteDeSubir, 1)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar, EstadoRequisitoPendiente.Rechazado, 2)]
    [InlineData(TratamientoRequisitosReingreso.Limpiar, EstadoRequisitoPendiente.PendienteDeSubir, 2)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar, EstadoRequisitoPendiente.Rechazado, 3)]
    public async Task Porteria_aplica_la_eleccion_sin_revelar_la_conclusion_medica(
        TratamientoRequisitosReingreso tratamiento, EstadoRequisitoPendiente? pendiente, int reincorporaciones)
    {
        var hoy = new DateOnly(2026, 11, 17);
        var ultima = Ahora.UtcDateTime.AddHours(-1);
        var corte = reincorporaciones == 1 ? ultima : ultima.AddDays(-2);
        _contrato.AnadirParticipacion(Guid.NewGuid(), hoy.AddDays(-6));
        void Volver(TratamientoRequisitosReingreso eleccion, DateTime instante)
        {
            var alta = DateOnly.FromDateTime(instante);
            _contrato.RetirarParticipacion(_contrato.EmpresaContratistaId, alta.AddDays(-1), _portero, instante.AddDays(-1));
            _contrato.AnadirParticipacion(_contrato.EmpresaContratistaId, alta, eleccion, _portero, instante);
        }

        if (reincorporaciones == 3)
            Volver(TratamientoRequisitosReingreso.Conservar, corte.AddDays(-2));
        Volver(tratamiento, corte);
        if (reincorporaciones > 1)
            Volver(TratamientoRequisitosReingreso.Conservar, ultima);

        Dar(_formacion, hoy.AddMonths(-1), subida: corte.AddDays(-2));
        Dar(_aptitud, hoy, ConclusionAptitud.Apto, subida: corte.AddMinutes(1));

        var dto = await ComprobarOk(Token());
        dto.Resultado.Should().Be(pendiente is null
            ? ResultadoComprobacionCredencial.Autorizado : ResultadoComprobacionCredencial.NoAutorizado);
        if (pendiente is not null)
            dto.RequisitosPendientes.Should().ContainSingle().Which.Estado.Should().Be(pendiente);

        Dar(_formacion, hoy, subida: corte.AddMinutes(2));
        (await ComprobarOk(Token())).Resultado.Should().Be(ResultadoComprobacionCredencial.Autorizado);
        Dar(_aptitud, hoy, ConclusionAptitud.NoApto, subida: corte.AddDays(-2));
        var bloqueada = await ComprobarOk(Token());
        bloqueada.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
        bloqueada.RequisitosPendientes.Should().ContainSingle().Which.ConsulteACoordinacion.Should().BeTrue();
    }

    private sealed class RelojDePorteria : TimeProvider
    {
        public DateTimeOffset Instante { get; set; } = new(2026, 11, 17, 22, 59, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Instante;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_el_pase_vence_durante_el_escaneo_solo_puede_cerrar_una_entrada_abierta(bool dentro)
    {
        EnRegla();
        var token = Token(fechaMaxima: new DateOnly(2026, 11, 17));
        if (dentro)
            (await Entrar(token)).EsExitoso.Should().BeTrue();
        var reloj = new RelojDePorteria();
        _contratos.AlLeerAsignaciones = _ =>
        {
            _contratos.AlLeerAsignaciones = null;
            reloj.Instante = reloj.Instante.AddMinutes(2);
        };
        var respuesta = await Comprobar(token, relojEscaneo: reloj);
        respuesta.EsExitoso.Should().BeTrue();
        respuesta.Valor.Should().BeEquivalentTo(dentro
            ? ComprobacionCredencialDto.SoloSalidaDe(_credencial.SujetoNombre, "12345678Z", EntradaAbierta())
            : ComprobacionCredencialDto.Caducado, "el código es auténtico y lo único que falla es la fecha");
        _trazas.Filas.Should().ContainSingle().Which.DatosDespues.Should().Be(dentro
            ? "{\"Resultado\":\"CredencialNoValida\",\"SoloSalida\":true}"
            : "{\"Resultado\":\"CarneCaducado\"}");
    }

    [Fact]
    public async Task Si_cambia_el_dia_al_auditar_no_entrega_la_autorizacion_del_dia_anterior_ni_duplica_la_traza()
    {
        EnRegla();
        var reloj = new RelojDePorteria();
        _trazas.AlGuardar = () => reloj.Instante = reloj.Instante.AddMinutes(2);
        var resultado = await Comprobar(Token(fechaMaxima: new DateOnly(2026, 11, 17)), relojEscaneo: reloj);
        resultado.Error.Codigo.Should().Be("Credencial.FechaInestable");
        _trazas.Filas.Should().ContainSingle();
    }

    [Fact]
    public async Task Una_regeneracion_durante_el_cotejo_no_autoriza_el_token_de_la_serie_anterior()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var token = Token();
        _contratos.AlLeerAsignaciones = _ =>
        {
            _contratos.AlLeerAsignaciones = null;
            _credencial.Regenerar(_credencial.SujetoNombre, "87654321X", _portero, Ahora.UtcDateTime);
            _contratos.DocumentosActuales[(_tenantContratista, _trabajador)] = "87654321X";
        };

        (await ComprobarOk(token)).Should().BeEquivalentTo(ComprobacionCredencialDto.NoValida);
    }

    [Fact]
    public async Task La_entrada_repite_el_cotejo_bajo_bloqueo_y_detecta_una_correccion_concurrente()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        _contratos.AlLeerAsignaciones = _ =>
        {
            if (_contratos.EvidenciasCotejadasAlGuardar.Count > 0)
                _contratos.DocumentosActuales[(_tenantContratista, _trabajador)] = "87654321X";
        };

        (await Entrar(Token())).Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada);
        _registros.Filas.Should().BeEmpty();
    }

    [Fact]
    public async Task El_documento_corregido_impide_otra_entrada_y_permite_cerrar_la_anterior()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var token = Token();
        (await Entrar(token)).EsExitoso.Should().BeTrue();
        _contratos.DocumentosActuales[(_tenantContratista, _trabajador)] = "87654321X";

        var dto = await ComprobarOk(token);
        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
        dto.RequiereReemision.Should().BeTrue();
        dto.DocumentoIdentidad.Should().Be("****678Z");
        (await Salir(token)).Valor.Veredicto.Should().Be(VeredictoRegistroAcceso.NoAutorizado);
        (await Entrar(token)).Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada);
        _registros.Filas.Should().HaveCount(2);
    }

    [Fact]
    public async Task La_unica_evidencia_rechazada_no_da_identidad_aunque_no_haya_requisitos_bloqueantes()
    {
        _plantillas.Plantillas.Clear();
        var evidencia = Dar(_formacion, new DateOnly(2026, 6, 1));
        var token = Token();
        (await Entrar(token)).EsExitoso.Should().BeTrue();
        evidencia.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "No se lee", _portero, Ahora.UtcDateTime);

        var dto = await ComprobarOk(token);
        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
        dto.RequiereReemision.Should().BeFalse();
        (await Salir(token)).EsExitoso.Should().BeTrue();
        (await Entrar(token)).Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada);
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(0, 1)]
    [InlineData(1, -1)]
    public async Task La_porteria_aplica_solo_la_fecha_del_Centro_de_Trabajo_consultado(int diasAqui, int diasEnOtro)
    {
        EnRegla();
        var hoy = DiaDeNegocio.De(Ahora.UtcDateTime);
        var limite = hoy.AddDays(diasAqui);
        var token = _firmante.Firmar(new CredencialParaFirmar(_credencial.Id, _credencial.Serie,
            [new CentroConFechaMaxima(Guid.NewGuid(), hoy.AddDays(diasEnOtro)),
             new CentroConFechaMaxima(_centro, limite)])).Single();

        var dto = await ComprobarOk(token);

        if (diasAqui < 0)
        {
            // La credencial sigue emitida y la serie es la vigente. Solo ha vencido el QR en este Centro de Trabajo.
            dto.Should().BeSameAs(ComprobacionCredencialDto.Caducado);
            dto.Resultado.Should().Be(ResultadoComprobacionCredencial.CarneCaducado);
            _trazas.Filas.Should().ContainSingle().Which.DatosDespues.Should().Be("{\"Resultado\":\"CarneCaducado\"}");
            return;
        }

        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.Autorizado);
        dto.CaducidadQr.Should().Be(limite);
        dto.FechaMaxima.Should().Be(limite);
        dto.LimiteContractualDelPase.Should().Be(limite);
    }

    [Fact]
    public async Task La_porteria_con_todo_en_regla_ve_Autorizado_con_nombre_DNI_parcial_Empresa_y_fecha_maxima()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);

        var dto = await ComprobarOk(Token());

        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.Autorizado);
        dto.ProyeccionCompleta.Should().BeFalse();
        dto.Nombre.Should().Be("Pilar Sanjuán Aznar");
        dto.DocumentoIdentidad.Should().Be("****678Z");
        (dto.EmpresaContratistaId, dto.EmpresaContratista).Should().Be((_contrato.EmpresaContratistaId, "Montajes Moncayo S.L."));
        dto.FechaMaxima.Should().Be(FechaMaxima);
        dto.LimiteContractualDelPase.Should().Be(FechaMaxima);
        dto.RequisitosPendientes.Should().BeEmpty();
        dto.TrabajadorId.Should().BeNull("el id del Trabajador en su Tenant TEC no es para la portería");
        dto.ContratoAccesoId.Should().BeNull();
    }

    [Fact]
    public async Task Un_contrato_acortado_limita_el_pase_aunque_el_QR_firmado_tenga_mas_vigencia()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var token = Token();
        var fin = new DateOnly(2026, 11, 20);
        _contrato.Actualizar(fin, CambioNotasContrato.Conservar, _portero, Ahora.UtcDateTime);

        var dto = await ComprobarOk(token);

        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.Autorizado);
        dto.FechaMaxima.Should().Be(fin);
        dto.CaducidadQr.Should().Be(FechaMaxima);
        dto.LimiteContractualDelPase.Should().Be(fin);
        dto.ContratoAccesoId.Should().BeNull();
    }

    [Theory]
    [InlineData(ConclusionAptitud.Apto)]
    [InlineData(ConclusionAptitud.NoApto)]
    public async Task El_carne_en_tolerancia_conserva_su_fecha_en_Aptos_hoy_y_en_ambas_proyecciones_de_la_credencial(
        ConclusionAptitud conclusion)
    {
        ArchivarEquivalenteMedico();
        Dar(_formacion, new DateOnly(2025, 11, 10));
        Dar(_aptitud, new DateOnly(conclusion == ConclusionAptitud.Apto ? 2026 : 2025, 6, 1), conclusion);

        var (fila, completa, porteria) = await Proyecciones();

        var vence = new DateOnly(2026, 11, 10);
        fila.Estado.Should().Be(EstadoAptitudInbound.EnTolerancia);
        fila.FechaVencimiento.Should().Be(vence);
        completa.ProyeccionCompleta.Should().BeTrue();
        porteria.ProyeccionCompleta.Should().BeFalse();
        foreach (var dto in new[] { completa, porteria })
        {
            dto.Resultado.Should().Be(ResultadoComprobacionCredencial.AutorizadoEnTolerancia);
            (dto.FechaMaxima, dto.LimiteContractualDelPase).Should().Be(((DateOnly?)null, (DateOnly?)null),
                "en tolerancia, el fin del contrato no dice hasta cuándo puede entrar");
            dto.CaducidadQr.Should().Be(FechaMaxima);
            dto.RequisitosPendientes.Should().Equal(new RequisitoPendienteDto(
                _formacion.Nombre, SujetoDelRequisitoInbound.Trabajador, EstadoRequisitoPendiente.EnTolerancia, vence, false));
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Sin_carne_ninguna_proyeccion_delata_un_No_apto_del_equivalente_archivado(bool ajeno, bool vigente)
    {
        ArchivarEquivalenteMedico();
        var otro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        otro.Suspender();
        _contratos.ListaContratos.Add(otro);
        // La misma identidad en las dos lecturas, sin evidencia de ninguno de los dos tipos en la de control.
        Dar(Tipo("Otro carné", GrupoTipoDocumento.HabilitacionesYOficios, SensibilidadDocumental.DatosPersonales),
            new DateOnly(2026, 1, 1));
        var control = await Proyecciones();
        control.Fila.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        control.Fila.Causa.Should().Be(CausaNoAptitudInbound.NoAcreditado);
        control.Fila.FechaVencimiento.Should().BeNull();
        control.Completa.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
        control.Porteria.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
        control.Completa.RequisitosPendientes.Should().Equal(new RequisitoPendienteDto(
            _formacion.Nombre, SujetoDelRequisitoInbound.Trabajador, EstadoRequisitoPendiente.NoAcreditado, null, false));
        control.Porteria.RequisitosPendientes.Should().Equal(new RequisitoPendienteDto(null, null, null, null, true));

        Dar(_aptitud, new DateOnly(vigente ? 2026 : 2025, 6, 1), ConclusionAptitud.NoApto, contrato: ajeno ? otro : _contrato);
        var actual = await Proyecciones();

        actual.Fila.Should().BeEquivalentTo(control.Fila);
        actual.Completa.Should().BeEquivalentTo(control.Completa);
        actual.Porteria.Should().BeEquivalentTo(control.Porteria);

        // Con carné vigente sí se distingue si llegó el bloqueo del otro contrato.
        Dar(_formacion, new DateOnly(2026, 9, 1));
        (await ComprobarOk(Token())).Resultado.Should().Be(vigente
            ? ResultadoComprobacionCredencial.NoAutorizado : ResultadoComprobacionCredencial.Autorizado);
    }

    private void ArchivarEquivalenteMedico()
    {
        _delCentro.RetirarRequisito(_delCentro.Requisitos.Single(r => r.TipoDocumentoId == _aptitud.Id).Id);
        var carne = _delCentro.Requisitos.Single(r => r.TipoDocumentoId == _formacion.Id);
        _plantillasConsulta.Equivalencias.Add(EquivalenciaDocumental.Crear(_aptitud, carne));
        _aptitud.Archivar(sustituto: null);
    }

    private async Task<(AptoHoyDto Fila, ComprobacionCredencialDto Completa, ComprobacionCredencialDto Porteria)> Proyecciones()
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var filas = await new ObtenerAptosHoyDelCentroQueryHandler(
                _contratos, new EvidenciasFalsas(_evidencias), _plantillasConsulta, _tipos, GestorConCartera(), new AutorizacionInboundQuePermite())
            .Handle(new ObtenerAptosHoyDelCentroQuery(_centro), CancellationToken.None);
        var completa = await ComprobarOk(Token(), ConPuerta(CapacidadInbound.ControlarAcceso, CapacidadInbound.ValidarInbound),
            usuario: Guid.NewGuid());
        return (filas.Single(), completa, await ComprobarOk(Token()));
    }

    [Fact]
    public async Task La_porteria_ve_Autorizado_en_tolerancia_con_el_requisito_y_su_vencimiento()
    {
        Dar(_formacion, new DateOnly(2025, 11, 10)); // venció el 10/11/2026: dentro de los 15 días
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);

        var dto = await ComprobarOk(Token());

        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.AutorizadoEnTolerancia);
        dto.RequisitosPendientes.Should().ContainSingle().Which.Should().Be(new RequisitoPendienteDto(
            _formacion.Nombre, SujetoDelRequisitoInbound.Trabajador, EstadoRequisitoPendiente.EnTolerancia, new DateOnly(2026, 11, 10), false));
    }

    [Theory]
    [InlineData("vencido")]
    [InlineData("no apto transcrito")]
    [InlineData("sin documento")]
    public async Task Un_requisito_de_salud_no_da_a_la_porteria_ni_nombre_ni_fecha_ni_estado(string caso)
    {
        Dar(_formacion, new DateOnly(2025, 10, 1)); // vencida fuera de tolerancia: sí sale con nombre, estado y fecha
        if (caso == "vencido")
            Dar(_aptitud, new DateOnly(2024, 1, 1), ConclusionAptitud.Apto);
        else if (caso == "no apto transcrito")
            Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.NoApto);

        var dto = await ComprobarOk(Token());

        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
        // La entrada genérica va siempre al final, detrás de los demás.
        dto.RequisitosPendientes.Should().Equal(
            new RequisitoPendienteDto(_formacion.Nombre, SujetoDelRequisitoInbound.Trabajador, EstadoRequisitoPendiente.Vencido,
                new DateOnly(2026, 10, 1), false),
            new RequisitoPendienteDto(null, null, null, null, ConsulteACoordinacion: true));
        var json = JsonSerializer.Serialize(dto);
        json.Should().NotContain(_aptitud.Nombre).And.NotContain("2025-01-01").And.NotContain("2024-01-01")
            .And.NotContain("2026-09-01", "ni el nombre ni la fecha del requisito de salud llegan a la portería");
    }

    [Fact]
    public async Task Dos_requisitos_de_salud_salen_en_una_sola_entrada_generica_para_no_delatar_cuantos_son()
    {
        var otraAptitud = Tipo("Reconocimiento para trabajos en altura", GrupoTipoDocumento.VigilanciaDeLaSalud,
            SensibilidadDocumental.CategoriaEspecialSalud);
        Requisito(otraAptitud);
        Dar(_formacion, new DateOnly(2026, 6, 1));

        var dto = await ComprobarOk(Token());

        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
        dto.RequisitosPendientes.Should().ContainSingle().Which.ConsulteACoordinacion.Should().BeTrue();
    }

    [Fact]
    public async Task Porteria_autoriza_por_el_contrato_en_regla_sin_citar_lo_rechazado_en_otro()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var otro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 2, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        Dar(_formacion, new DateOnly(2026, 6, 1), contrato: otro)
            .Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "No se lee", _portero, Ahora.UtcDateTime);

        var dto = await ComprobarOk(Token());
        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.Autorizado);
        dto.EmpresaContratistaId.Should().Be(_contrato.EmpresaContratistaId);
        dto.RequisitosPendientes.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Porteria_recupera_una_subida_con_fecha_ausente_o_sujeto_incorrecto_sin_autorizar_la_entrada(bool sinFecha)
    {
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var ahora = Ahora.UtcDateTime;
        var original = new SubidaParaIndiceInbound(Guid.NewGuid(), _trabajador, _formacion.Nombre, ahora.AddMinutes(-2));
        var anterior = PendienteValidacionInbound.Indexar(new(_contrato.Id, original.DocumentoId),
            sinFecha ? _trabajador : Guid.NewGuid(), _formacion.Id, ahora.AddMinutes(-1), sinFecha ? null : original.SubidoUtc);
        _indice.Filas.Add(anterior);
        (await ComprobarOk(Token())).RequisitosPendientes.Single(p => p.Requisito == _formacion.Nombre).Estado
            .Should().Be(EstadoRequisitoPendiente.SinDocumentoValidado);

        var conciliador = new ConciliadorIndiceInbound(_contratos, new EvidenciasFalsas(_evidencias), _plantillasConsulta, _tipos);
        _indice.Filas.AddRange(await conciliador.ConciliarAsync(_contrato.Id, [original], [anterior], ahora, default));
        anterior.Estado.Should().Be(EstadoPendienteValidacionInbound.Retirado);
        var actual = _indice.Filas.Single(p => p.EstaPendiente);
        actual.TrabajadorOrigenId.Should().Be(_trabajador);
        actual.SubidoEnUtc.Should().Be(original.SubidoUtc);
        var despues = await ComprobarOk(Token());
        despues.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
        despues.RequisitosPendientes.Single(p => p.Requisito == _formacion.Nombre).Estado
            .Should().Be(EstadoRequisitoPendiente.PendienteDeValidar);
    }

    [Fact]
    public async Task Porteria_muestra_la_renovacion_conciliada_sobre_un_rechazo_sin_autorizar_la_entrada()
    {
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        Dar(_formacion, new DateOnly(2026, 6, 1))
            .Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "No se lee", _portero, Ahora.UtcDateTime);
        var antes = await ComprobarOk(Token());
        antes.RequisitosPendientes.Single(p => p.Requisito == _formacion.Nombre).Estado
            .Should().Be(EstadoRequisitoPendiente.Rechazado);

        var conciliador = new ConciliadorIndiceInbound(_contratos, new EvidenciasFalsas(_evidencias), _plantillasConsulta, _tipos);
        var nueva = new SubidaParaIndiceInbound(Guid.NewGuid(), _trabajador, _formacion.Nombre, Ahora.UtcDateTime);
        var salud = new SubidaParaIndiceInbound(Guid.NewGuid(), _trabajador, _aptitud.Nombre, nueva.SubidoUtc);
        _indice.Filas.AddRange(await conciliador.ConciliarAsync(_contrato.Id, [nueva, salud], [], Ahora.UtcDateTime, default));
        _indice.Filas.Should().ContainSingle().Which.DocumentoOrigenId.Should().Be(nueva.DocumentoId);
        var despues = await ComprobarOk(Token());
        despues.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
        var pendiente = despues.RequisitosPendientes.Single(p => p.Requisito == _formacion.Nombre);
        pendiente.Estado.Should().Be(EstadoRequisitoPendiente.PendienteDeValidar);
        pendiente.ConsulteACoordinacion.Should().BeTrue();
    }

    [Fact]
    public async Task Porteria_solo_deriva_a_coordinacion_las_subidas_del_sujeto_y_contrato_sin_autorizar_la_entrada()
    {
        var seguro = Tipo("Seguro", GrupoTipoDocumento.SegurosYMutua, SensibilidadDocumental.SinDatosPersonales,
            AmbitoAplicacion.Empresa);
        RequisitoDe(seguro, EntidadRequisito.Empresa);
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var ahora = Ahora.UtcDateTime;
        void Subir(Guid? quien, TipoDocumento tipo, Guid contrato, DateTime fecha) =>
            _indice.Filas.Add(PendienteValidacionInbound.Indexar(new(contrato, Guid.NewGuid()), quien, tipo.Id, fecha, fecha));

        Subir(_trabajador, seguro, _contrato.Id, ahora);
        Subir(null, _formacion, _contrato.Id, ahora);
        Subir(Guid.NewGuid(), _formacion, _contrato.Id, ahora);
        Subir(_trabajador, _formacion, Guid.NewGuid(), ahora);
        Subir(_trabajador, _formacion, _contrato.Id, ahora.AddSeconds(1));
        (await ComprobarOk(Token())).RequisitosPendientes.Should().HaveCount(2)
            .And.OnlyContain(p => p.Estado == EstadoRequisitoPendiente.SinDocumentoValidado && !p.ConsulteACoordinacion);

        Subir(_trabajador, _formacion, _contrato.Id, ahora);
        var mixto = await ComprobarOk(Token());
        mixto.RequisitosPendientes.Single(p => p.Requisito == seguro.Nombre).ConsulteACoordinacion.Should().BeFalse();
        mixto.RequisitosPendientes.Single(p => p.Requisito == _formacion.Nombre).ConsulteACoordinacion.Should().BeTrue();
        Subir(null, seguro, _contrato.Id, ahora);
        var dto = await ComprobarOk(Token());
        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
        dto.LimiteContractualDelPase.Should().BeNull();
        dto.RequisitosPendientes.Should().HaveCount(2)
            .And.OnlyContain(p => p.ConsulteACoordinacion && p.Estado == EstadoRequisitoPendiente.PendienteDeValidar);
    }

    [Fact]
    public async Task Un_rechazo_materializado_durante_el_escaneo_prevalece_sobre_el_indice_antiguo()
    {
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var inicio = Ahora.UtcDateTime;
        var subida = inicio.AddMinutes(-2);
        var id = Guid.NewGuid();
        var autor = Guid.NewGuid();
        var emision = new DateOnly(2026, 6, 1);
        var huella = new string('a', 64);
        _indice.Filas.Add(PendienteValidacionInbound.Indexar(new(_contrato.Id, id), _trabajador, _formacion.Id, subida, subida));
        var veredicto = VeredictoInbound.Rechazar(new(_contrato.Id, _tenantContratista, id, huella, _formacion.Id, emision, null),
            ViaVeredictoInbound.Manual, CausaRechazoEvidenciaInbound.Ilegible, "Ilegible", autor, inicio.AddMinutes(-1));
        _indice.Veredictos.Add(veredicto);
        _evidencias.Add(EvidenciaInbound.Registrar(new(_contrato.Id, _tenantContratista, id, Guid.NewGuid()), _formacion.Id,
            new(_trabajador, "Pilar Sanjuán Aznar", "12345678Z"), emision, null, false, null, new("copia.pdf", huella),
            autor, inicio.AddSeconds(1), subida, veredictoPrevio: veredicto));

        var dto = (await Comprobar(Token(), relojEscaneo: new RelojEscaneo())).Valor;
        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
        var pendiente = dto.RequisitosPendientes.Should().ContainSingle().Which;
        pendiente.Estado.Should().Be(EstadoRequisitoPendiente.Rechazado);
        pendiente.ConsulteACoordinacion.Should().BeFalse();
    }

    [Fact]
    public async Task Porteria_no_distingue_si_hay_una_subida_de_salud_sin_validar()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        var antes = await ComprobarOk(Token());
        _indice.Filas.Add(PendienteValidacionInbound.Indexar(new(_contrato.Id, Guid.NewGuid()), _trabajador,
            _aptitud.Id, Ahora.UtcDateTime, Ahora.UtcDateTime));
        var despues = await ComprobarOk(Token());
        despues.Should().BeEquivalentTo(antes);
        despues.RequisitosPendientes.Should().Equal(new RequisitoPendienteDto(null, null, null, null, true));
    }

    [Fact]
    public async Task La_porteria_distingue_sin_documento_validado_de_rechazado()
    {
        var seguro = Tipo("Seguro de responsabilidad civil", GrupoTipoDocumento.SegurosYMutua, SensibilidadDocumental.SinDatosPersonales,
            AmbitoAplicacion.Empresa);
        RequisitoDe(seguro, EntidadRequisito.Empresa);
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var rechazada = Dar(_formacion, new DateOnly(2026, 6, 1));
        rechazada.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "No se lee la fecha.", Guid.NewGuid(), Ahora.UtcDateTime);

        var dto = await ComprobarOk(Token());

        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
        dto.RequisitosPendientes.Should().Equal(
            new RequisitoPendienteDto(seguro.Nombre, SujetoDelRequisitoInbound.EmpresaContratista,
                EstadoRequisitoPendiente.SinDocumentoValidado, null, false),
            new RequisitoPendienteDto(_formacion.Nombre, SujetoDelRequisitoInbound.Trabajador, EstadoRequisitoPendiente.Rechazado, null, false));
        JsonSerializer.Serialize(dto).Should().NotContain("No se lee", "el motivo del rechazo no sale");
    }

    [Fact]
    public async Task Un_Trabajador_sin_evidencia_en_un_contrato_que_cuente_en_el_Centro_es_No_autorizado_sin_requisitos()
    {
        var dto = await ComprobarOk(Token());

        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
        dto.Nombre.Should().Be("Pilar Sanjuán Aznar");
        dto.DocumentoIdentidad.Should().Be("****678Z");
        dto.RequisitosPendientes.Should().BeEmpty();
        dto.EmpresaContratistaId.Should().BeNull();
    }

    [Theory]
    [InlineData("retirada")]
    [InlineData("retirada hoy")]
    public async Task Con_la_participacion_de_su_Empresa_contratista_retirada_la_credencial_es_No_autorizado_aunque_otra_participacion_siga_activa(
        string caso)
    {
        // IN-44, parte 2c1: el test que pide el encargo, en la portería. Todo en regla y el contrato vinculado, Activo y vigente.
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        (await ComprobarOk(Token())).Resultado.Should().Be(ResultadoComprobacionCredencial.Autorizado, "control: antes de la retirada entra");
        var hoy = new DateOnly(2026, 11, 17);
        _contrato.AnadirParticipacion(Guid.NewGuid(), new DateOnly(2026, 6, 1));

        _contrato.RetirarParticipacion(
            _contrato.EmpresaContratistaId, caso == "retirada hoy" ? hoy : hoy.AddDays(-7), Guid.NewGuid(), Ahora.UtcDateTime);

        var dto = await ComprobarOk(Token());
        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
        dto.RequisitosPendientes.Should().BeEmpty();
        dto.EmpresaContratistaId.Should().BeNull("sin participación vigente no hay Empresa contratista que citar");
        dto.LimiteContractualDelPase.Should().BeNull();
        _contrato.TenantContratistaId.Should().Be(_tenantContratista, "el contrato sigue vinculado: esa columna ya no decide");
    }

    [Fact]
    public async Task La_entrada_generica_de_salud_va_al_final_aunque_por_nombre_le_tocara_antes_para_no_delatar_cual_es()
    {
        // «Certificado de aptitud» va por nombre entre «Carné…» y «Formación…»: en ese hueco, la portería sabría cuál es.
        var electrica = Tipo("Formación en riesgo eléctrico", GrupoTipoDocumento.HabilitacionesYOficios, SensibilidadDocumental.DatosPersonales);
        Requisito(electrica);
        Dar(_formacion, new DateOnly(2025, 10, 1));

        var dto = await ComprobarOk(Token());

        dto.RequisitosPendientes.Select(r => r.Requisito).Should().Equal(_formacion.Nombre, electrica.Nombre, null);
        dto.RequisitosPendientes[^1].ConsulteACoordinacion.Should().BeTrue();
    }

    [Fact]
    public async Task Con_dos_contratos_en_el_Centro_la_Empresa_contratista_es_la_del_contrato_que_da_los_pendientes()
    {
        var otra = new Empresa("Andamios Ebro S.L.");
        _empresas.ListaEmpresas.Add(otra);
        var anterior = ContratoAcceso.Crear(_cliente, _centro, otra.Id, new DateOnly(2025, 6, 1), null, null);
        anterior.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(anterior);
        Dar(_formacion, new DateOnly(2025, 10, 1), contrato: anterior); // en el anterior, vencida; en el reciente, nada

        var dto = await ComprobarOk(Token());

        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
        (dto.EmpresaContratistaId, dto.EmpresaContratista).Should().Be((otra.Id, "Andamios Ebro S.L."),
            "la Empresa y los pendientes salen del mismo contrato, no la del más reciente con los del otro");
        dto.RequisitosPendientes.Should().Contain(r => r.Requisito == _formacion.Nombre && r.Estado == EstadoRequisitoPendiente.Vencido);
    }

    [Fact]
    public async Task Una_credencial_del_mismo_Trabajador_emitida_para_otro_Tenant_TEC_no_toma_la_aptitud_del_contrato_ajeno()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        _credenciales.Filas.Clear();
        var deOtroTec = CredencialAcceso.Emitir(
            new CredencialAcceso.Sujeto(Guid.NewGuid(), _trabajador, "Pilar Sanjuán Aznar", "12345678Z"), Guid.NewGuid(),
            Ahora.UtcDateTime.AddDays(-1), serieAnterior: null);
        _credenciales.Filas.Add(deOtroTec);
        var token = _firmante.Firmar(new CredencialParaFirmar(
            deOtroTec.Id, deOtroTec.Serie, [new CentroConFechaMaxima(_centro, FechaMaxima)])).Single();

        var dto = await ComprobarOk(token);

        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
        dto.RequisitosPendientes.Should().BeEmpty();
        dto.EmpresaContratistaId.Should().BeNull();
    }

    [Fact]
    public async Task Un_No_apto_en_un_contrato_de_otro_Centro_no_bloquea_la_porteria_de_este()
    {
        // Simétrico del siguiente: el «No apto» posterior al apto bloquea si es de un contrato de este Centro, no de otro.
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var enOtroCentro = ContratoAcceso.Crear(_cliente, Guid.NewGuid(), _contrato.EmpresaContratistaId, new DateOnly(2026, 1, 1), null, null);
        enOtroCentro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(enOtroCentro);
        Dar(_aptitud, new DateOnly(2026, 10, 1), ConclusionAptitud.NoApto, contrato: enOtroCentro);

        var dto = await ComprobarOk(Token());

        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.Autorizado);
        dto.RequisitosPendientes.Should().BeEmpty();
    }

    [Fact]
    public async Task La_porteria_sin_cartera_ve_No_autorizado_si_un_contrato_Suspendido_del_Centro_tiene_un_No_apto_posterior_al_apto()
    {
        // La portería no tiene cartera: el «No apto» de un contrato que no cuenta se lee igual sin pasar por la Asignación de
        // Cartera. Si se leyera con ella, la portería, que no ve ningún Cliente empresarial, dejaría entrar con el apto anterior.
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var suspendido = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
        suspendido.VincularTenantContratista(_tenantContratista);
        suspendido.Suspender();
        _contratos.ListaContratos.Add(suspendido);
        Dar(_aptitud, new DateOnly(2026, 10, 1), ConclusionAptitud.NoApto, contrato: suspendido);

        var dto = await ComprobarOk(Token());

        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado,
            "el «No apto» Aceptado del contrato Suspendido es posterior al apto y bloquea también en la portería");
        dto.RequisitosPendientes.Should().Equal(new RequisitoPendienteDto(null, null, null, null, ConsulteACoordinacion: true));
        JsonSerializer.Serialize(dto).Should().NotContain(_aptitud.Nombre).And.NotContain("2026-10-01");

        Dar(_aptitud, new DateOnly(2026, 10, 2), ConclusionAptitud.Apto, contrato: suspendido);
        (await ComprobarOk(Token())).Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado,
            "el del Suspendido levanta el bloqueo, pero este contrato pide su propio certificado");
        Dar(_aptitud, new DateOnly(2026, 10, 2), ConclusionAptitud.Apto);
        (await ComprobarOk(Token())).Resultado.Should().Be(ResultadoComprobacionCredencial.Autorizado);
        _evidencias.Last().Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "Mal transcrito", _portero, Ahora.UtcDateTime);
        (await ComprobarOk(Token())).Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
    }

    [Fact]
    public async Task Un_No_apto_en_correccion_no_autoriza_hasta_que_se_acepta_la_correccion()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        Dar(_aptitud, new DateOnly(2026, 10, 1), ConclusionAptitud.NoApto);
        var noApto = _evidencias.Last();
        noApto.Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "No corresponde", _portero, Ahora.UtcDateTime);

        var dto = await ComprobarOk(Token());

        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
        dto.RequisitosPendientes.Should().Equal(new RequisitoPendienteDto(null, null, null, null, ConsulteACoordinacion: true));

        Dar(_aptitud, new DateOnly(2026, 10, 1), ConclusionAptitud.Apto);
        (await ComprobarOk(Token())).Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado, "del mismo día y sin enlazar no lo levanta");
        _evidencias.Last().QueCorrigeA(noApto.Id);
        (await ComprobarOk(Token())).Resultado.Should().Be(ResultadoComprobacionCredencial.Autorizado);
    }

    // ---------------------------------------------------------------- Proyección completa (Gestor CAE)

    [Fact]
    public async Task El_Gestor_CAE_cuya_cartera_no_ve_el_Cliente_empresarial_no_recibe_la_aptitud_aunque_vea_el_Centro()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);

        var dto = await ComprobarOk(Token(), ConPuerta(CapacidadInbound.ControlarAcceso, CapacidadInbound.ValidarInbound),
            usuario: Guid.NewGuid(), alcance: new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid()],
                centroIdsVisibles: [_centro]));

        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado,
            "la proyección completa sigue la Asignación de Cartera; solo la portería la sustituye por el Centro asignado");
        dto.RequisitosPendientes.Should().BeEmpty();
    }

    [Fact]
    public async Task El_Gestor_CAE_con_ValidarInbound_ve_la_proyeccion_completa_y_el_requisito_de_salud_con_nombre_pero_sin_fecha()
    {
        Dar(_formacion, new DateOnly(2025, 10, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.NoApto, venc: new DateOnly(2027, 3, 1));

        var dto = await ComprobarOk(Token(), ConPuerta(CapacidadInbound.ControlarAcceso, CapacidadInbound.ValidarInbound), usuario: Guid.NewGuid());

        dto.ProyeccionCompleta.Should().BeTrue();
        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
        dto.DocumentoIdentidad.Should().Be("12345678Z");
        dto.TrabajadorId.Should().Be(_trabajador);
        dto.ContratoAccesoId.Should().Be(_contrato.Id);
        dto.RequisitosPendientes.Should().Equal(
            new RequisitoPendienteDto(_formacion.Nombre, SujetoDelRequisitoInbound.Trabajador, EstadoRequisitoPendiente.Vencido,
                new DateOnly(2026, 10, 1), false),
            new RequisitoPendienteDto(_aptitud.Nombre, SujetoDelRequisitoInbound.Trabajador, EstadoRequisitoPendiente.NoAcreditado, null, false));
        JsonSerializer.Serialize(dto).Should().NotContain("2027-03-01", "ni el Gestor CAE recibe la fecha de un requisito de salud aquí");
    }

    [Fact]
    public async Task El_Gestor_CAE_con_el_Centro_fuera_de_su_alcance_recibe_la_denegacion_sin_mirar_el_token()
    {
        var resultado = await Comprobar(Token(), ConPuerta(CapacidadInbound.ControlarAcceso, CapacidadInbound.ValidarInbound),
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [Guid.NewGuid()]));

        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _firmante.Verificaciones.Should().Be(0);
    }

    // ---------------------------------------------------------------- Denegación

    [Fact]
    public async Task Sin_ControlarAcceso_se_deniega_sin_verificar_el_token()
    {
        var resultado = await Comprobar(Token(), ConPuerta(CapacidadInbound.LeerInbound));

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _firmante.Verificaciones.Should().Be(0);
    }

    [Fact]
    public async Task La_porteria_en_un_Centro_que_no_le_asignaron_recibe_la_denegacion_sin_verificar_el_token()
    {
        var otroCentro = Guid.NewGuid();
        var resultado = await Comprobar(Token(otroCentro), ConPuerta(CapacidadInbound.ControlarAcceso), centro: otroCentro);

        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _firmante.Verificaciones.Should().Be(0);
    }

    [Fact]
    public async Task La_porteria_sin_usuario_actual_recibe_la_denegacion()
    {
        var resultado = await Comprobar(Token(), ConPuerta(CapacidadInbound.ControlarAcceso), usuario: Guid.Empty);

        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
    }

    // ---------------------------------------------------------------- Credencial no válida, indistinguible

    [Theory]
    [InlineData("firma alterada")]
    [InlineData("kid desconocido")]
    [InlineData("vacío")]
    [InlineData("demasiado largo")]
    [InlineData("de otro Tenant TCE")]
    [InlineData("revocada")]
    [InlineData("caducada")]
    [InlineData("serie antigua")]
    [InlineData("otro Centro")]
    public async Task Sin_entrada_abierta_una_credencial_que_no_vale_da_siempre_la_misma_respuesta_sin_ningun_dato(string caso)
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var token = Token();
        switch (caso)
        {
            case "firma alterada": token = token[..^1] + (token[^1] == 'A' ? 'B' : 'A'); break;
            case "kid desconocido": token = token.Replace("v1.k1.", "v1.k9.", StringComparison.Ordinal); break;
            case "vacío": token = ""; break;
            case "demasiado largo": _firmante.Aceptar(token = new string('x', 5000), _credencial.Id, 1, _centro, FechaMaxima); break;
            case "de otro Tenant TCE": _credenciales.Filas.Clear(); break; // la RLS y el filtro de Tenant no la devuelven
            case "revocada": _credencial.Revocar(MotivoRevocacionCredencial.PerdidaOExtravio, Guid.NewGuid(), Ahora.UtcDateTime); break;
            case "caducada": _credencial.Caducar(Ahora.UtcDateTime); break;
            case "serie antigua": _credencial.Regenerar("Pilar Sanjuán Aznar", "12345678Z", Guid.NewGuid(), Ahora.UtcDateTime); break;
            case "otro Centro": token = Token(Guid.NewGuid()); break;
        }

        var dto = await ComprobarOk(token);

        dto.Should().BeSameAs(ComprobacionCredencialDto.NoValida);
        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.CredencialNoValida);
        (dto.Nombre, dto.DocumentoIdentidad, dto.EmpresaContratistaId, dto.FechaMaxima).Should().Be(((string?)null, (string?)null, (Guid?)null, (DateOnly?)null));
        dto.RequisitosPendientes.Should().BeEmpty();
    }

    // ---------------------------------------------------------------- No escribe, salvo su fila de auditoría

    [Fact]
    public void El_handler_solo_escribe_su_fila_de_auditoria_por_el_repositorio_de_las_lecturas_auditadas()
    {
        var parametros = typeof(ComprobarCredencialQueryHandler).GetConstructors().Single().GetParameters().Select(p => p.ParameterType).ToList();

        parametros.Should().NotContain(t => typeof(IUnitOfWork).IsAssignableFrom(t) || typeof(IDescarteCambiosPendientes).IsAssignableFrom(t),
            "comprobar no confirma nada de la bitácora ni de la credencial (O6): sin unidad de trabajo el handler no puede llamar a "
            + "SaveChanges; que tampoco deje altas ni cambios pendientes en los repositorios que recibe lo fija "
            + "Comprobar_cien_veces_solo_deja_sus_cien_filas_de_auditoria");
        parametros.Should().NotContain(typeof(IRegistroAccesoRepository),
            "de la bitácora solo lee la última fila (ILectorUltimoRegistroAcceso), sin Agregar ni GuardarAsync");
        parametros.Select(t => t.Name).Should().Equal(
            [
                "IFirmanteCredencialAcceso", "ICredencialAccesoRepository", "IUsuarioControlAccesoCentroRepository",
                "IContratosAccesoQueryContext", "IEvidenciasInboundQueryContext", "IPlantillasRequisitosQueryContext",
                "ITiposDocumentoQueryContext", "IEmpresasQueryContext", "IAlcanceDatosService",
                "ICurrentUserService", "IAutorizacionInbound", "IActorAuditoria", nameof(IRegistroAccesoDatoSensibleRepository),
                nameof(ILectorUltimoRegistroAcceso),
                nameof(IPendientesValidacionInboundQueryContext), nameof(IVeredictosInboundQueryContext), nameof(TimeProvider),
                nameof(DisponibilidadReconocimientoMedicoEnPorteria),
            ],
            "la única escritura es la fila de auditoría de cada comprobación (O0-1), por el repositorio de las lecturas auditadas, "
            + "que guarda solo esa fila y falla cerrado con cambios ajenos pendientes; de la bitácora solo lee la última fila, para "
            + "ofrecer la salida (O0-3b); una dependencia nueva se revisa aquí");
    }

    [Fact]
    public async Task Comprobar_cien_veces_solo_deja_sus_cien_filas_de_auditoria()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var antes = (_credencial.Serie, _credencial.Estado, _credencial.RegeneradaEnUtc, _credencial.RevocadaEnUtc);
        var token = Token();

        for (var i = 0; i < 100; i++)
            (await ComprobarOk(token)).Resultado.Should().Be(ResultadoComprobacionCredencial.Autorizado);

        _trazas.Filas.Should().HaveCount(100, "una fila de auditoría por comprobación (O0-1), y nada más");
        _credenciales.Agregadas.Should().Be(0);
        _asignaciones.Cambios.Should().Be(0);
        _credenciales.Filas.Should().ContainSingle();
        (_credencial.Serie, _credencial.Estado, _credencial.RegeneradaEnUtc, _credencial.RevocadaEnUtc).Should().Be(antes);
    }

    // ---------------------------------------------------------------- Una fila por comprobación (O0-1, decisión del 2026-11-25)

    [Fact]
    public async Task Cada_comprobacion_deja_su_fila_con_el_Centro_el_resultado_quien_comprobo_y_la_hora_sin_token_ni_datos_del_Trabajador()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var token = Token();

        (await ComprobarOk(token)).Resultado.Should().Be(ResultadoComprobacionCredencial.Autorizado);

        var traza = _trazas.Filas.Should().ContainSingle().Subject;
        (traza.EntidadTipo, traza.EntidadId, traza.Accion).Should().Be(
            (RegistroAuditoria.EntidadTipoComprobacionCredencial, _centro, RegistroAuditoria.AccionCredencialComprobada));
        (traza.UsuarioId, traza.ActorRealUsuarioId).Should().Be(((Guid?)_portero, (Guid?)_portero));
        traza.FechaUtc.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1), "la fila lleva la hora de la comprobación");
        traza.DatosAntes.Should().BeNull();
        traza.DatosDespues.Should().Be("{\"Resultado\":\"Autorizado\"}");
        SinDatosDelTrabajador(traza, token);
    }

    [Fact]
    public async Task Una_credencial_que_no_vale_tambien_deja_su_fila_sin_el_token()
    {
        const string alterado = "v1.k1.alterado";

        (await ComprobarOk(alterado)).Should().Be(ComprobacionCredencialDto.NoValida);

        var traza = _trazas.Filas.Should().ContainSingle().Subject;
        traza.DatosDespues.Should().Be("{\"Resultado\":\"CredencialNoValida\"}");
        SinDatosDelTrabajador(traza, alterado);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tras_la_baja_del_Centro_sin_entradas_abiertas_no_se_comprueba_la_credencial(bool conCartera)
    {
        _asignaciones.CentroEliminado = _centro;
        var puerta = conCartera
            ? ConPuerta(CapacidadInbound.ControlarAcceso, CapacidadInbound.ValidarInbound)
            : ConPuerta(CapacidadInbound.ControlarAcceso);

        (await Comprobar(Token(), puerta)).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _firmante.Verificaciones.Should().Be(0);
        _trazas.Filas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tras_la_baja_del_Centro_incluso_una_credencial_apta_solo_permite_cerrar_su_entrada(bool conCartera)
    {
        EnRegla();
        var token = Token();
        (await Entrar(token)).EsExitoso.Should().BeTrue();
        _asignaciones.CentroEliminado = _centro;
        _asignaciones.ConEntradasAbiertas = true;
        var puerta = conCartera ? ConPuerta(CapacidadInbound.ControlarAcceso, CapacidadInbound.ValidarInbound) : null;

        var dto = await ComprobarOk(token, puerta);

        dto.Should().BeEquivalentTo(ComprobacionCredencialDto.SoloSalidaDe(_credencial.SujetoNombre, "12345678Z", EntradaAbierta()));
        var traza = _trazas.Filas.Should().ContainSingle().Which;
        traza.DatosDespues.Should().Be("{\"Resultado\":\"CredencialNoValida\",\"SoloSalida\":true}");
        SinDatosDelTrabajador(traza, token);
        (await Entrar(token)).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        (await Salir(token)).EsExitoso.Should().BeTrue();
        // Queda otra persona dentro, pero la última fila de este Trabajador ya es una salida.
        (await Comprobar(token, puerta)).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _trazas.Filas.Should().ContainSingle();
    }

    [Fact]
    public async Task Tras_la_baja_la_credencial_reemitida_vigente_permite_comprobar_y_cerrar_la_entrada_del_Trabajador()
    {
        EnRegla();
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        _credencial.Revocar(MotivoRevocacionCredencial.PerdidaOExtravio, _portero, Ahora.UtcDateTime);
        var nueva = CredencialAcceso.Emitir(
            new CredencialAcceso.Sujeto(_tenantContratista, _trabajador, "Pilar Sanjuán Aznar", "12345678Z"),
            _portero, Ahora.UtcDateTime, _credencial.Serie);
        _credenciales.Filas.Add(nueva);
        var token = _firmante.Firmar(new CredencialParaFirmar(
            nueva.Id, nueva.Serie, [new CentroConFechaMaxima(_centro, FechaMaxima)])).Single();
        _asignaciones.CentroEliminado = _centro;
        _asignaciones.ConEntradasAbiertas = true;

        (await ComprobarOk(token)).Should().BeEquivalentTo(ComprobacionCredencialDto.SoloSalidaDe(nueva.SujetoNombre, "12345678Z", EntradaAbierta()));
        (await Entrar(token)).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        (await Salir(token)).EsExitoso.Should().BeTrue();
        _registros.Filas.Select(f => (f.Tipo, f.CredencialId)).Should().Equal(
            (TipoRegistroAcceso.Entrada, _credencial.Id), (TipoRegistroAcceso.Salida, nueva.Id));
    }

    [Fact]
    public async Task Tras_la_baja_un_token_caducado_sin_entrada_propia_otro_Centro_o_una_firma_invalida_no_dan_salida_ni_traza()
    {
        _asignaciones.CentroEliminado = _centro;
        _asignaciones.ConEntradasAbiertas = true;
        _registros.Filas.Add(EntradaYaRegistrada(Guid.NewGuid(), _credencial.Id));
        (await Comprobar(Token())).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _registros.Filas.Add(EntradaYaRegistrada(_centro, Guid.NewGuid()));
        (await Comprobar(Token(fechaMaxima: Ayer))).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);

        _registros.Filas.Clear();
        _registros.Filas.Add(EntradaYaRegistrada(_centro, _credencial.Id));
        (await Comprobar(Token(Guid.NewGuid()))).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        (await Comprobar(Token() + "alterado")).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        (await Comprobar(Token(), ConPuerta())).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _asignaciones.Filas.Clear();
        (await Comprobar(Token())).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _trazas.Filas.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_capacidad_o_fuera_del_Centro_asignado_no_hay_fila()
    {
        (await Comprobar(Token(), ConPuerta())).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        (await Comprobar(Token(), centro: Guid.NewGuid())).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);

        _trazas.Filas.Should().BeEmpty("la denegación no escribe nada");
    }

    [Fact]
    public async Task La_fila_separa_al_Actor_real_del_Usuario_simulado_y_lleva_la_via_de_acceso()
    {
        var actorReal = Guid.NewGuid();
        var operacion = Guid.NewGuid();
        var actor = new ActorAuditoria(actorReal, _portero, TipoViaAcceso.OperacionDelegada, operacion);

        (await Comprobar(Token(), actor: actor)).EsExitoso.Should().BeTrue();

        var fila = _trazas.Filas.Should().ContainSingle().Subject;
        (fila.UsuarioId, fila.ActorRealUsuarioId, fila.ViaAcceso, fila.ViaAccesoId).Should().Be(
            ((Guid?)_portero, (Guid?)actorReal, (TipoViaAccesoAuditoria?)TipoViaAccesoAuditoria.OperacionDelegada, (Guid?)operacion),
            "el usuario de la fila es el simulado, y el Actor real y la vía van aparte, como en cualquier fila de auditoría");
        fila.TipoActor.Should().Be((TipoActorAuditoria)actor.ResolverTipoActor());
    }

    private void SinDatosDelTrabajador(RegistroAuditoria traza, string token)
    {
        var texto = traza.DatosDespues!;
        foreach (var prohibido in new[]
                 {
                     token, _credencial.Id.ToString(), _trabajador.ToString(), _tenantContratista.ToString(), "Pilar", "Sanjuán",
                     "12345678Z", "678Z", "Montajes",
                 })
            texto.Should().NotContain(prohibido);
    }

    // ---------------------------------------------------------------- Montaje

    private string Token(Guid? centro = null, DateOnly? fechaMaxima = null) =>
        _firmante.Firmar(new CredencialParaFirmar(
            _credencial.Id, _credencial.Serie, [new CentroConFechaMaxima(centro ?? _centro, fechaMaxima ?? FechaMaxima)])).Single();

    private static Puerta ConPuerta(params CapacidadInbound[] concedidas) => new(concedidas);

    private async Task<ComprobacionCredencialDto> ComprobarOk(
        string token, Puerta? puerta = null, Guid? usuario = null, AlcanceDatosServiceFalso? alcance = null)
    {
        var resultado = await Comprobar(token, puerta, alcance, usuario: usuario);
        resultado.EsExitoso.Should().BeTrue();
        return resultado.Valor;
    }

    /// <summary>El Gestor CAE con una Asignación de Cartera que ve el Cliente empresarial y el Centro.</summary>
    private AlcanceDatosServiceFalso GestorConCartera() =>
        new(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [_centro]);

    /// <summary>
    /// Por defecto, el alcance real de cada papel: la portería, sin cartera (su alcance de datos es ninguno, como el rol
    /// Control de acceso con AlcanceDatosService); el Gestor CAE, con cartera sobre el Cliente empresarial y el Centro.
    /// </summary>
    private async Task<Result<ComprobacionCredencialDto>> Comprobar(
        string token, Puerta? puerta = null, AlcanceDatosServiceFalso? alcance = null, Guid? centro = null, Guid? usuario = null,
        ActorAuditoria? actor = null, TimeProvider? relojEscaneo = null)
    {
        puerta ??= ConPuerta(CapacidadInbound.ControlarAcceso);
        alcance ??= puerta.Concede(CapacidadInbound.ValidarInbound) ? GestorConCartera() : new AlcanceDatosServiceFalso(tieneAccesoTotal: false);
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var quien = usuario == Guid.Empty ? (Guid?)null : usuario ?? _portero;
        var handler = new ComprobarCredencialQueryHandler(
            _firmante, _credenciales, _asignaciones, _contratos, new EvidenciasFalsas(_evidencias),
            _plantillasConsulta, _tipos, _empresas, alcance,
            new UsuarioActual(quien), puerta,
            new ActorAuditoriaFijoFalso(actor ?? (quien is { } id ? ActorAuditoria.Normal(id) : null)), _trazas, _registros,
            _indice, _indice, relojEscaneo ?? new RelojFijo(Ahora), _reconocimientoMedico);
        return await handler.Handle(new ComprobarCredencialQuery(token, centro ?? _centro), CancellationToken.None);
    }

    private TipoDocumento Tipo(
        string nombre, GrupoTipoDocumento grupo, SensibilidadDocumental sensibilidad, AmbitoAplicacion ambito = AmbitoAplicacion.Trabajador)
    {
        var tipo = new TipoDocumento(nombre, 12, aplicaVencimientoAutomatico: true, orden: 1, ambito, sensibilidad: sensibilidad);
        tipo.EstablecerGrupo(grupo);
        _tipos.ListaTiposDocumento.Add(tipo);
        return tipo;
    }

    private void Requisito(TipoDocumento tipo, int? tolerancia = null) => RequisitoDe(tipo, EntidadRequisito.Trabajador, tolerancia);

    private void RequisitoDe(TipoDocumento tipo, EntidadRequisito entidad, int? tolerancia = null)
    {
        var requisito = _delCentro.AnadirRequisito(tipo, requisitoBase: null, new AtributosRequisito(
            OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 12, tolerancia, true, null, DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
        requisito.Entidad.Should().Be(entidad, "el ámbito del tipo decide a quién se le pide");
    }

    private EvidenciaInbound Dar(
        TipoDocumento tipo, DateOnly emision, ConclusionAptitud? conclusion = null, DateOnly? venc = null, ContratoAcceso? contrato = null,
        DateTime? subida = null)
    {
        var deEmpresa = tipo.AmbitoAplicacion == AmbitoAplicacion.Empresa;
        var evidencia = EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia((contrato ?? _contrato).Id, _tenantContratista, Guid.NewGuid(), Guid.NewGuid()),
            tipo.Id,
            new EvidenciaInbound.Sujeto(deEmpresa ? null : _trabajador, deEmpresa ? "Montajes Moncayo S.L." : "Pilar Sanjuán Aznar",
                deEmpresa ? null : "12345678Z"),
            emision, venc, soloConclusionAptitud: conclusion is not null, conclusion,
            new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)),
            Guid.NewGuid(), Ahora.UtcDateTime, subida);
        _evidencias.Add(evidencia);
        if (!deEmpresa)
            _contratos.SembrarAsignacion(contrato ?? _contrato, _tenantContratista, _trabajador);
        return evidencia;
    }

    internal sealed class Puerta(CapacidadInbound[] concedidas) : IAutorizacionInbound
    {
        public bool Concede(CapacidadInbound capacidad) => concedidas.Contains(capacidad);

        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(concedidas.Contains(capacidad));
    }

    /// <summary>Las filas que el handler guarda por el repositorio de las lecturas auditadas.</summary>
    private sealed class TrazasFalsas : IRegistroAccesoDatoSensibleRepository
    {
        public Action? AlGuardar { get; set; }
        public List<RegistroAuditoria> Filas { get; } = [];

        public Task GuardarAsync(RegistroAuditoria registro, CancellationToken cancellationToken = default)
        {
            Filas.Add(registro);
            AlGuardar?.Invoke();
            return Task.CompletedTask;
        }
    }

    /// <summary>Reconoce solo los tokens que firmó (como una firma de verdad, sin la criptografía): cualquier otro texto da null.</summary>
    private sealed class FirmanteFalso : IFirmanteCredencialAcceso
    {
        private readonly Dictionary<string, CredencialVerificada> _firmados = new(StringComparer.Ordinal);

        public int Verificaciones { get; private set; }

        public IReadOnlyList<string> Firmar(CredencialParaFirmar credencial)
        {
            var centros = string.Join(",", credencial.Centros.Select(c => $"{c.CentroId:N}:{c.FechaMaxima:yyyyMMdd}"));
            var token = $"v1.k1.{credencial.CredencialId:N}.{credencial.Serie}.{centros}.{Guid.NewGuid():N}";
            _firmados[token] = new CredencialVerificada("k1", credencial.CredencialId, credencial.Serie, credencial.Centros);
            return [token];
        }

        public void Aceptar(string token, Guid credencialId, int serie, Guid centro, DateOnly fechaMaxima) =>
            _firmados[token] = new CredencialVerificada("k1", credencialId, serie, [new CentroConFechaMaxima(centro, fechaMaxima)]);

        /// <summary>Como la rotación de emergencia (O0-2): nada de lo firmado hasta ahora vuelve a verificar.</summary>
        public void RetirarTodo() => _firmados.Clear();

        public CredencialVerificada? Verificar(string? token)
        {
            Verificaciones++;
            return token is not null && _firmados.TryGetValue(token, out var verificada) ? verificada : null;
        }

        public IReadOnlyList<ClavePublicaCredencial> ClavesPublicasVigentes() => [];
    }

    private sealed class CredencialesFalsas : ICredencialAccesoRepository
    {
        public Task<DateOnly> DiaDeLaTransaccionAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public List<string> Traza { get; set; } = [];

        public Task<Result<T>> ConVigenciaBloqueadaAsync<T>(
            Guid contratoId, Guid tenantOrigenId, Guid trabajadorId, bool incluirTodosLosDelTenantTec,
            Func<Guid?, IReadOnlyCollection<Guid>, CancellationToken, Task<Result<T>>> operacion, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public List<CredencialAcceso> Filas { get; } = [];
        public int Agregadas { get; private set; }

        public Task<CredencialAcceso?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Comprobar lee sin seguimiento: una copia rastreada seguiría Emitida tras revocarla.");

        public Task<CredencialAcceso?> ObtenerParaComprobarAsync(Guid id, CancellationToken cancellationToken = default)
        {
            Traza.Add($"lee:{id}");
            return Task.FromResult(Filas.SingleOrDefault(c => c.Id == id));
        }

        public Task<CredencialAcceso?> ObtenerEmitidaDelTrabajadorAsync(
            Guid tenantOrigenId, Guid trabajadorOrigenId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Comprobar lee la credencial del token, no la del Trabajador.");

        public Task<int?> ObtenerUltimaSerieDelTrabajadorAsync(
            Guid tenantOrigenId, Guid trabajadorOrigenId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Comprobar no emite.");

        public Task<IReadOnlyList<CredencialAcceso>> ListarDeLosTrabajadoresAsync(
            IReadOnlyCollection<Guid> trabajadorOrigenIds, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Comprobar lee la credencial del token, no las del Trabajador.");

        public void Agregar(CredencialAcceso credencial)
        {
            Agregadas++;
            Filas.Add(credencial);
        }
    }

    private sealed class AsignacionesFalsas : IUsuarioControlAccesoCentroRepository
    {
        public List<string> Traza { get; set; } = [];
        public Guid? CentroEliminado { get; set; }
        public bool ConEntradasAbiertas { get; set; }

        public Task BloquearVigenciaDeCentrosAsync(IReadOnlyCollection<Guid> centroIds) => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<Guid, (string Nombre, Guid ClienteEmpresarialId)>> CentrosDeBajaAsignadosAsync(
            IReadOnlyCollection<Guid> centrosAsignados, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyDictionary<Guid, string>> CentrosDeBajaConEntradasAbiertasAsync(
            IReadOnlyCollection<Guid> centrosAsignados, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<Guid, string>>(ConEntradasAbiertas && CentroEliminado is { } id && centrosAsignados.Contains(id)
                ? new Dictionary<Guid, string> { [id] = "Planta Norte" }
                : new Dictionary<Guid, string>());

        public Task<bool> CentroVigenteAsync(Guid centroId, CancellationToken cancellationToken = default) =>
            Task.FromResult(centroId != CentroEliminado);

        public List<UsuarioControlAccesoCentro> Filas { get; } = [];
        public int Cambios { get; private set; }

        public Task<IReadOnlyList<UsuarioControlAccesoCentro>> ObtenerDeUsuarioAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<UsuarioControlAccesoCentro>>(Filas.Where(f => f.UsuarioId == usuarioId).ToList());

        public void Agregar(UsuarioControlAccesoCentro asignacion) => Cambios++;

        public void Retirar(UsuarioControlAccesoCentro asignacion) => Cambios++;

        public Task BloquearDeUsuarioAsync(Guid tenantId, Guid usuarioId, CancellationToken cancellationToken = default)
        {
            Traza.Add($"usuario:{tenantId}:{usuarioId}");
            return Task.CompletedTask;
        }
    }

    private sealed class UsuarioActual(Guid? id) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult(id);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("ControlAcceso");
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>("ControlAcceso");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private sealed class EvidenciasFalsas(List<EvidenciaInbound> evidencias, List<string>? traza = null) : IEvidenciasInboundQueryContext
    {
        public IQueryable<EvidenciaInbound> EvidenciasInbound
        {
            get
            {
                traza?.Add("evalua");
                return new TestAsyncQueryable<EvidenciaInbound>(evidencias.AsQueryable());
            }
        }
    }

    private sealed class IndiceFalso : IPendientesValidacionInboundQueryContext, IVeredictosInboundQueryContext
    {
        public List<PendienteValidacionInbound> Filas { get; } = [];
        public List<VeredictoInbound> Veredictos { get; } = [];
        public IQueryable<PendienteValidacionInbound> PendientesValidacionInbound =>
            new TestAsyncQueryable<PendienteValidacionInbound>(Filas.AsQueryable());
        public IQueryable<VeredictoInbound> VeredictosInbound =>
            new TestAsyncQueryable<VeredictoInbound>(Veredictos.AsQueryable());
    }

    private sealed class RelojEscaneo : TimeProvider
    {
        private int _lecturas;
        public override DateTimeOffset GetUtcNow() => Ahora.AddSeconds(_lecturas++);
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }
}
