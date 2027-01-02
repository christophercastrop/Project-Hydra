using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AutorizacionesLectura;

/// <summary>
/// Requerimientos del Tenant TEC (demo Inbound, P1): requisito de la lectura inversa X-2 × sujeto asignado × documento
/// vigente propio. Lo que de verdad aísla el Tenant TCE es la función <c>app_inbound_tec_requerimientos()</c> bajo
/// <c>cae_app_runtime</c> (integración, solo en CI); aquí se prueba el cruce que hace el handler con los datos propios.
/// </summary>
public partial class ObtenerRequerimientosTecQueryTests
{
    private const string Administrador = "Administrador";

    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();
    private readonly Guid _contrato = Guid.NewGuid();
    private readonly Guid _centro = Guid.NewGuid();
    private readonly Guid _tenantTce = Guid.NewGuid();
    private readonly AsignacionesContratoQueryContextFalso _asignaciones = new();
    private readonly TrabajadoresQueryContextFalso _trabajadores = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly DocumentosQueryContextFalso _documentos = new();
    private readonly ConfiguracionQueryContextFalso _configuracion = new();
    private readonly List<RequisitoTecDto> _requisitos = [];

    private readonly Empresa _propia = new("Montajes Moncayo S.L.");
    private readonly Trabajador _asignado;
    private readonly Trabajador _noAsignado;
    private readonly TipoDocumento _formacion = new("Formación en altura", null, false, 1, AmbitoAplicacion.Trabajador,
        sensibilidad: SensibilidadDocumental.DatosPersonales);
    private readonly TipoDocumento _seguro = new("Seguro de responsabilidad civil", null, false, 2, AmbitoAplicacion.Empresa,
        sensibilidad: SensibilidadDocumental.SinDatosPersonales);

    public ObtenerRequerimientosTecQueryTests()
    {
        _asignado = Trabajador.DeEmpresa(_propia.Id, "Luis", "Gómez Ara", "12345678Z");
        _noAsignado = Trabajador.DeEmpresa(_propia.Id, "Ana", "Pérez", "00000000T");
        _empresas.ListaEmpresas.Add(_propia);
        _trabajadores.ListaTrabajadores.AddRange([_asignado, _noAsignado]);
        _tipos.ListaTiposDocumento.AddRange([_formacion, _seguro]);
        _configuracion.ListaParametrosSistema.Add(new ParametroSistema(30, 7));
    }

    private sealed class PuertaQueNiega : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    private RequisitoTecDto Requisito(
        string tipo, string entidad = "Trabajador", Guid? contrato = null, string ambito = "GeneralTec", string capa = "DeCentro",
        TiposContratacion contrataciones = TiposContratacion.Todos, string sePideA = "Todos", Guid? centro = null) =>
        new(contrato ?? _contrato, "Logística Delta Sur", centro ?? _centro, "Planta Zaragoza Norte", "Logística Delta Sur S.A.",
            Guid.NewGuid(), Guid.NewGuid(), tipo, entidad, "Certificado vigente", "Fija", 12, 0, true, ambito, capa, sePideA,
            (int)contrataciones);

    /// <summary>Asigna Trabajadores a un contrato de acceso y a un Centro (C4, B-09b), como AsignarTrabajadorContratoAccesoCommand.</summary>
    private void Asignar(Guid? contrato = null, Guid? centro = null, bool retirada = false, params Trabajador[] trabajadores)
    {
        foreach (var t in trabajadores)
        {
            var asignacion = AsignacionTrabajadorContratoAcceso.Asignar(
                _tenantTce, contrato ?? _contrato, centro ?? _centro, t.Id, Guid.NewGuid(), DateTime.UtcNow.AddMinutes(-1));
            if (retirada)
                asignacion.Retirar(Guid.NewGuid(), DateTime.UtcNow);
            _asignaciones.Asignaciones.Add(asignacion);
        }
    }

    private Documento DocumentoDe(Trabajador trabajador, TipoDocumento tipo, VigenciaDocumento vigencia)
    {
        var documento = Documento.DeTrabajador(trabajador.Id, tipo.Id, _hoy.AddMonths(-2), vigencia, "clave-original");
        _documentos.ListaDocumentos.Add(documento);
        return documento;
    }

    private ObtenerRequerimientosTecQueryHandler Handler(
        LectorRequerimientosTecFalso? lector = null, string? rol = Administrador, IAutorizacionInbound? puerta = null,
        ReferenciasCorreccionTec? referencias = null) =>
        new(lector ?? new LectorRequerimientosTecFalso(_requisitos, _tenantTce), _asignaciones, _trabajadores, _empresas,
            _tipos, _documentos, _configuracion, new CurrentUserServiceFalso(Guid.NewGuid(), rol),
            puerta ?? new AutorizacionInboundQuePermite(), _veredictos, referencias, _equivalencias);

    private Task<IReadOnlyList<RequerimientoTecDto>> Leer(ObtenerRequerimientosTecQueryHandler? handler = null, bool conVeredictos = true) =>
        (handler ?? Handler()).Handle(new ObtenerRequerimientosTecQuery(conVeredictos), CancellationToken.None);

    private readonly LectorVeredictosTecFalso _veredictos = new();

    private static readonly DateTime Validada = new(2026, 11, 10, 9, 30, 0, DateTimeKind.Utc);
    private static readonly DateTime Rechazada = new(2026, 11, 11, 12, 15, 0, DateTimeKind.Utc);

    private void Veredicto(RequisitoTecDto requisito, Documento documento, EstadoVeredictoTec estado, DateTime fecha,
        string? motivo = null, Guid? contrato = null, Guid? tipo = null, bool tipoTceAdmiteTolerancia = false,
        Guid? anterior = null)
    {
        _veredictos.Anteriores[documento.Id] = anterior;
        _veredictos.Filas.Add(new VeredictoTecDto(
            contrato ?? requisito.ContratoAccesoId, documento.Id, tipo ?? requisito.TipoDocumentoId, estado,
            estado == EstadoVeredictoTec.Rechazada ? CausaRechazoEvidenciaInbound.Ilegible : null, motivo, fecha,
            documento.FechaEmision, documento.FechaVencimiento, tipoTceAdmiteTolerancia));
    }

    private EvidenciaInbound Aceptar(RequisitoTecDto requisito, Documento documento, bool tipoTceAdmiteTolerancia = false)
    {
        Veredicto(requisito, documento, EstadoVeredictoTec.Aceptada, Validada, tipoTceAdmiteTolerancia: tipoTceAdmiteTolerancia);
        return EvidenciaInbound.Registrar(
            new(_contrato, Guid.NewGuid(), documento.Id, Guid.NewGuid()), requisito.TipoDocumentoId,
            new(_asignado.Id, _asignado.Nombre, null), documento.FechaEmision, documento.FechaVencimiento,
            false, null, new("evidencia.pdf", new string('a', 64)), Guid.NewGuid(), Validada);
    }

    private ResultadoRequisito AptitudDelTenantTce(TipoDocumento tipoDocumentoTce, params EvidenciaInbound[] evidencias)
    {
        var tipo = _requisitos[0].TipoDocumentoId;
        var admiteTolerancia = ReglaToleranciaRequisito.AdmiteTolerancia(tipoDocumentoTce);
        var niveles = _requisitos.Where(n => n.BloqueaAcceso).Select(n => new NivelRequisitoExigido(
            [new VigenciaNivel(Enum.Parse<ModoVigenciaRequisito>(n.ModoVigencia), n.VigenciaMeses)],
            n.TipoDocumentoNombre, admiteTolerancia ? n.ToleranciaDias ?? 0 : 0, RevelaSalud: false, new HashSet<Guid> { tipo },
            new HashSet<Guid>())
        { AceptadaDesdeUtc = null }).ToList();
        return ValoradorRequisitoInbound.Evaluar(
            [new(_requisitos[0].TipoDocumentoNombre, tipo, niveles)], evidencias, _hoy, SujetoDelRequisitoInbound.Trabajador)
            .Single().Resultado;
    }

    [Theory]
    [InlineData(TratamientoRequisitosReingreso.Conservar, EstadoRequerimientoTecSinVeredicto.PendienteDeValidar)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar, EstadoRequerimientoTecSinVeredicto.RechazadoPorReingreso)]
    [InlineData(TratamientoRequisitosReingreso.Limpiar, EstadoRequerimientoTecSinVeredicto.PendienteDeSubir)]
    public async Task El_reingreso_se_aplica_al_original_aunque_se_valide_despues_y_solo_en_su_contrato(
        TratamientoRequisitosReingreso tratamiento, EstadoRequerimientoTecSinVeredicto estado)
    {
        var original = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));
        var corte = original.CreadoEnUtc.AddMinutes(1);
        var requisito = Requisito(_formacion.Nombre) with { TratamientoReingreso = tratamiento, ReingresoEnUtc = corte };
        var otro = requisito with { ContratoAccesoId = Guid.NewGuid(), TratamientoReingreso = null, ReingresoEnUtc = null };
        _requisitos.AddRange([requisito, otro]);
        Asignar(trabajadores: [_asignado]);
        Asignar(otro.ContratoAccesoId, trabajadores: [_asignado]);

        (await Leer(conVeredictos: false)).Single(f => f.ContratoAccesoId == _contrato).Estado.Should().Be(estado);
        Veredicto(requisito, original, EstadoVeredictoTec.Aceptada, corte.AddMinutes(2));
        Veredicto(otro, original, EstadoVeredictoTec.Aceptada, corte.AddMinutes(2));
        var filas = await Leer();
        filas.Single(f => f.ContratoAccesoId == otro.ContratoAccesoId).Veredicto!.DocumentoOrigenId.Should().Be(original.Id);
        var fila = filas.Single(f => f.ContratoAccesoId == _contrato);
        fila.Estado.Should().Be(estado);
        if (tratamiento == TratamientoRequisitosReingreso.Conservar)
            fila.Veredicto!.DocumentoOrigenId.Should().Be(original.Id);
        else
        {
            fila.DocumentosVigentes.Should().Be(0);
            fila.DocumentoVencimiento.Should().BeNull();
            fila.Veredicto.Should().BeNull("el rechazo de la Participación no crea un veredicto del documento");
        }
    }

    [Theory]
    [InlineData(TratamientoRequisitosReingreso.Conservar)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar)]
    [InlineData(TratamientoRequisitosReingreso.Limpiar)]
    public async Task Una_subida_posterior_espera_validacion_y_luego_acredita(TratamientoRequisitosReingreso tratamiento)
    {
        var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));
        var requisito = Requisito(_formacion.Nombre) with
        {
            TratamientoReingreso = tratamiento,
            ReingresoEnUtc = documento.CreadoEnUtc.AddMinutes(-1),
        };
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        var pendiente = (await Leer()).Single();
        pendiente.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeValidar);
        pendiente.Veredicto.Should().BeNull();

        Veredicto(requisito, documento, EstadoVeredictoTec.Aceptada, documento.CreadoEnUtc.AddMinutes(1));
        (await Leer()).Single().Veredicto!.DocumentoOrigenId.Should().Be(documento.Id);
    }

    [Fact]
    public async Task Dos_Trabajadores_con_el_mismo_nombre_llevan_cada_uno_su_documento_enmascarado()
    {
        var homonimo = Trabajador.DeEmpresa(_propia.Id, _asignado.Nombre, _asignado.Apellidos, "00000001R");
        _trabajadores.ListaTrabajadores.Add(homonimo);
        _requisitos.AddRange([Requisito("Formación en altura"), Requisito("Seguro de responsabilidad civil", entidad: "Empresa")]);
        Asignar(trabajadores: [_asignado, homonimo]);

        var filas = await Leer();

        var trabajadores = filas.Where(f => f.Sujeto == SujetoRequerimientoTec.Trabajador).ToList();
        trabajadores.Select(f => f.SujetoNombre).Distinct().Should().ContainSingle();
        trabajadores.ToDictionary(f => f.SujetoId, f => f.SujetoDocumento).Should().BeEquivalentTo(new Dictionary<Guid, string>
        {
            [_asignado.Id] = "****678Z",
            [homonimo.Id] = "****001R",
        });
        filas.Single(f => f.Sujeto == SujetoRequerimientoTec.Empresa).SujetoDocumento.Should().BeEmpty();
    }

    [Fact]
    public async Task RevalidacionB23_el_Tec_distingue_la_capa_pendiente_y_no_hereda_la_aceptacion()
    {
        var requisito = Requisito("Formación en altura");
        var otro = requisito with { RequisitoId = Guid.NewGuid(), CapaPlantilla = "PorActividad" };
        _requisitos.AddRange([requisito, otro]);
        Asignar(trabajadores: [_asignado]);
        var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));
        Veredicto(requisito, documento, EstadoVeredictoTec.Aceptada, Validada);
        var revision = new RevisionNivelTecDto(otro.RequisitoId, EstadoRevisionNivelTec.Pendiente, Rechazada, true);
        _veredictos.Filas[0] = _veredictos.Filas[0] with { Revisiones = [revision] };

        var fila = (await Leer()).Single();
        fila.Veredicto.Should().BeNull();
        fila.PendienteDeValidacion.Should().Be(new OriginalParaCorreccionTec(documento.Id, documento.Version)
        { RevisionPendiente = revision });
        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeValidar);
        fila.Niveles.Single(n => n.RequisitoId == requisito.RequisitoId).Revision.Should().BeNull();
        fila.Niveles.Single(n => n.RequisitoId == otro.RequisitoId).Revision.Should().Be(revision);
        (await Leer(conVeredictos: false)).Single().Niveles.Should().OnlyContain(n => n.Revision == null);

        _veredictos.Filas[0] = _veredictos.Filas[0] with
        {
            Revisiones = [revision with { Estado = EstadoRevisionNivelTec.Incompleta }]
        };
        var incompleta = (await Leer()).Single();
        incompleta.OriginalRechazado.Should().Be(new OriginalParaCorreccionTec(documento.Id, documento.Version)
        {
            Rechazo = new(requisito.ContratoAccesoId, requisito.TipoDocumentoId, Rechazada, true,
                revision with { Estado = EstadoRevisionNivelTec.Incompleta })
        });
        incompleta.PendienteDeValidacion.Should().BeNull();
        incompleta.Veredicto.Should().Be(new VeredictoRequerimientoTecDto(
            EstadoVeredictoTec.Rechazada, null, Rechazada, documento.Id, true));

        _veredictos.Filas[0] = _veredictos.Filas[0] with
        {
            Revisiones = [revision with { Estado = EstadoRevisionNivelTec.Validada }]
        };
        (await Leer()).Single().Veredicto!.Estado.Should().Be(EstadoVeredictoTec.Aceptada);
    }

    [Fact]
    public async Task RevalidacionB23_la_sustitucion_conserva_la_revision_y_solo_se_corrige_el_nuevo_original()
    {
        var requisito = Requisito("Formación en altura");
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        var anterior = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));
        Veredicto(requisito, anterior, EstadoVeredictoTec.Aceptada, Validada);
        var revision = new RevisionNivelTecDto(requisito.RequisitoId, EstadoRevisionNivelTec.Pendiente, Rechazada, false);
        _veredictos.Filas[0] = _veredictos.Filas[0] with { Revisiones = [revision] };
        (await Leer()).Single().PendienteDeValidacion!.RevisionPendiente.Should().Be(revision);
        var nuevo = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(8)));
        (await Leer()).Single().PendienteDeValidacion.Should().BeNull("hay dos originales vigentes");
        anterior.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        var fila = (await Leer()).Single();
        fila.Veredicto.Should().BeNull();
        fila.DocumentosVigentes.Should().Be(1);
        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeValidar);
        fila.Niveles.Single().Revision.Should().Be(revision);
        fila.PendienteDeValidacion.Should().Be(new OriginalParaCorreccionTec(nuevo.Id, nuevo.Version));
    }

    [Fact]
    public async Task Un_alta_independiente_pendiente_no_desplaza_la_aceptacion_en_vigor_con_revision_de_nivel()
    {
        var requisito = Requisito("Formación en altura");
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        var anterior = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(3)));
        Veredicto(requisito, anterior, EstadoVeredictoTec.Aceptada, Validada);
        _veredictos.Filas[0] = _veredictos.Filas[0] with
        {
            Revisiones = [new(requisito.RequisitoId, EstadoRevisionNivelTec.Rechazada, Rechazada, false)]
        };
        var independiente = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(9)));

        var fila = (await Leer()).Single();

        fila.DocumentoVencimiento.Should().Be(_hoy.AddMonths(3),
            "el alta no sustituye a nada: el Tenant TCE sigue aplicando la aceptación y su revisión de nivel");
        fila.PendienteDeValidacion.Should().BeNull();
        _ = independiente;
        fila.Niveles.Single().Revision!.Estado.Should().Be(EstadoRevisionNivelTec.Rechazada);
    }

    [Fact]
    public async Task Un_alta_independiente_rechazada_no_desplaza_la_aceptacion_en_vigor_con_revision_de_nivel()
    {
        var requisito = Requisito("Formación en altura");
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        var anterior = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(3)));
        Veredicto(requisito, anterior, EstadoVeredictoTec.Aceptada, Validada);
        _veredictos.Filas[0] = _veredictos.Filas[0] with
        {
            Revisiones = [new(requisito.RequisitoId, EstadoRevisionNivelTec.Rechazada, Rechazada, false)]
        };
        var independiente = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(9)));
        Veredicto(requisito, independiente, EstadoVeredictoTec.Rechazada, Rechazada, "Falta el sello");

        var fila = (await Leer()).Single();

        fila.Veredicto!.DocumentoOrigenId.Should().Be(anterior.Id,
            "el alta no sustituye a nada: el Tenant TCE sigue aplicando la aceptación y su revisión de nivel");
        fila.DocumentoVencimiento.Should().Be(_hoy.AddMonths(3));
    }

    [Fact]
    public async Task Renovar_desde_el_plan_una_aceptacion_vencida_sustituye_a_su_original()
    {
        var requisito = Requisito("Formación en altura");
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        var anterior = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddDays(-1)));
        anterior.CorregirVigencia(_hoy.AddMonths(-3), anterior.Vigencia);
        Veredicto(requisito, anterior, EstadoVeredictoTec.Aceptada, Validada);

        var fila = (await Leer()).Single();
        var tarea = ObtenerPlanDocumentalTecQueryHandler.Componer(_contrato, [fila], Panorama())!
            .Sujetos.Single().Requerimientos.Single();

        tarea.Tarea.Should().Be(TareaDocumentalTec.Renovar);
        tarea.AdmiteSubida.Should().BeTrue();
        tarea.OriginalParaCorreccion!.DocumentoId.Should().Be(anterior.Id, "renovar es sustituir el original aceptado");
    }

    [Fact]
    public async Task RevalidacionB23_una_renovacion_posterior_sin_veredicto_conserva_su_propia_correccion()
    {
        var requisito = Requisito("Formación en altura");
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        var anterior = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddDays(-1)));
        anterior.CorregirVigencia(_hoy.AddMonths(-3), anterior.Vigencia);
        Veredicto(requisito, anterior, EstadoVeredictoTec.Aceptada, Validada);
        _veredictos.Filas[0] = _veredictos.Filas[0] with
        {
            Revisiones = [new(requisito.RequisitoId, EstadoRevisionNivelTec.Rechazada, Rechazada, false)]
        };
        var nuevo = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));
        var fila = (await Leer()).Single();
        fila.Veredicto.Should().BeNull();
        fila.PendienteDeValidacion.Should().Be(new OriginalParaCorreccionTec(nuevo.Id, nuevo.Version));
        fila.Niveles.Single().Revision!.Estado.Should().Be(EstadoRevisionNivelTec.Rechazada);
        fila.RequiereRenovacion.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevalidacionB23_un_plazo_vencido_no_se_oculta_por_una_revision_pendiente(bool mismaCapa)
    {
        var requisito = Requisito("Formación en altura") with { VigenciaMeses = 1 };
        var pendiente = mismaCapa ? requisito : requisito with { RequisitoId = Guid.NewGuid(), VigenciaMeses = 6 };
        _requisitos.Add(requisito);
        if (!mismaCapa)
            _requisitos.Add(pendiente);
        Asignar(trabajadores: [_asignado]);
        var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));
        Veredicto(requisito, documento, EstadoVeredictoTec.Aceptada, Validada);
        _veredictos.Filas[0] = _veredictos.Filas[0] with
        {
            Revisiones = [new(pendiente.RequisitoId, EstadoRevisionNivelTec.Pendiente, Rechazada, false)]
        };
        var fila = (await Leer()).Single();
        fila.RequiereRenovacion.Should().BeTrue();
        fila.PendienteDeValidacion.Should().BeNull();
        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeSubir);
        fila.DocumentoVencimiento.Should().Be(documento.FechaEmision.AddMonths(1));
        fila.Veredicto.Should().BeNull();
    }

    [Fact]
    public async Task RevalidacionB23_dos_originales_distintos_pueden_acreditar_un_nivel_cada_uno()
    {
        var nivel = Requisito("Formación en altura");
        var otro = nivel with { RequisitoId = Guid.NewGuid(), CapaPlantilla = "PorActividad" };
        _requisitos.AddRange([nivel, otro]);
        Asignar(trabajadores: [_asignado]);
        foreach (var capa in _requisitos)
        {
            var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));
            Veredicto(nivel, documento, EstadoVeredictoTec.Aceptada, Validada);
            _veredictos.Filas[^1] = _veredictos.Filas[^1] with
            {
                Revisiones = [new(capa.RequisitoId, EstadoRevisionNivelTec.Pendiente, Rechazada, false)]
            };
        }
        var fila = (await Leer()).Single();
        fila.Veredicto!.Estado.Should().Be(EstadoVeredictoTec.Aceptada);
        fila.Niveles.Should().OnlyContain(n => n.Revision == null);
    }

    [Fact]
    public async Task Con_el_documento_Aceptado_por_el_Tenant_TCE_el_requerimiento_lleva_Validado_y_su_vigencia()
    {
        var requisito = Requisito("Formación en altura");
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));
        Veredicto(requisito, documento, EstadoVeredictoTec.Aceptada, Validada);

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.Veredicto.Should().Be(new VeredictoRequerimientoTecDto(EstadoVeredictoTec.Aceptada, null, Validada, documento.Id));
        fila.PendienteDeValidacion.Should().BeNull();
        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeValidar, "el estado sin veredicto sigue diciendo que hay documento");
        fila.DocumentoVencimiento.Should().Be(_hoy.AddMonths(6));
        fila.EstadoDocumento.Should().Be(EstadoDocumento.Vigente);
    }

    [Theory]
    [InlineData(GrupoTipoDocumento.HabilitacionesYOficios)]
    [InlineData(null)]
    public async Task Entre_dos_niveles_bloqueantes_el_Tenant_TEC_aplica_la_tolerancia_del_catalogo_del_Tenant_TCE(
        GrupoTipoDocumento? grupoDelTipoTec)
    {
        var tipoTce = new TipoDocumento("Certificación de oficio", null, false, 3, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        tipoTce.EstablecerGrupo(GrupoTipoDocumento.HabilitacionesYOficios);
        var tipoTec = new TipoDocumento(tipoTce.Nombre, null, false, 3, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        tipoTec.EstablecerGrupo(grupoDelTipoTec);
        _tipos.ListaTiposDocumento.Add(tipoTec);
        var enTolerancia = Requisito(tipoTce.Nombre) with { TipoDocumentoId = tipoTce.Id, VigenciaMeses = 1, ToleranciaDias = 90 };
        var bloquea = enTolerancia with
        {
            RequisitoId = Guid.NewGuid(),
            CapaPlantilla = "PorActividad",
            ModoVigencia = "LaPoneElDocumento",
            VigenciaMeses = null,
            ToleranciaDias = 0,
        };
        _requisitos.AddRange([enTolerancia, bloquea]);
        Asignar(trabajadores: [_asignado]);
        var vencimientoBloqueante = _hoy.AddDays(-3);
        var documento = DocumentoDe(_asignado, tipoTec, VigenciaDocumento.VenceEl(vencimientoBloqueante));
        var evidencia = Aceptar(enTolerancia, documento, tipoTceAdmiteTolerancia: true);

        var aptitud = AptitudDelTenantTce(tipoTce, evidencia);
        var fila = (await Leer()).Should().ContainSingle().Subject;

        evidencia.FechaEmision.AddMonths(1).Should().BeBefore(vencimientoBloqueante);
        aptitud.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        aptitud.Vencimiento.Should().Be(vencimientoBloqueante);
        fila.DocumentoVencimiento.Should().Be(aptitud.Vencimiento);
        fila.EstadoDocumento.Should().Be(EstadoDocumento.Vencido);
    }

    [Fact]
    public async Task Un_nivel_que_no_bloquea_se_muestra_pero_no_fija_la_vigencia_global_del_Tenant_TEC()
    {
        var bloquea = Requisito("Formación en altura") with { VigenciaMeses = 6 };
        var informativo = bloquea with
        {
            RequisitoId = Guid.NewGuid(),
            CapaPlantilla = "PorActividad",
            VigenciaMeses = 1,
            BloqueaAcceso = false,
        };
        _requisitos.AddRange([bloquea, informativo]);
        Asignar(trabajadores: [_asignado]);
        var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(8)));
        var evidencia = Aceptar(bloquea, documento);

        var aptitud = AptitudDelTenantTce(_formacion, evidencia);
        var fila = (await Leer()).Should().ContainSingle().Subject;

        aptitud.Estado.Should().Be(EstadoAptitudInbound.Apto);
        aptitud.Vencimiento.Should().Be(evidencia.FechaEmision.AddMonths(6));
        fila.Niveles.Should().HaveCount(2);
        fila.DocumentoVencimiento.Should().Be(aptitud.Vencimiento);
        fila.EstadoDocumento.Should().Be(EstadoDocumento.Vigente);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(EstadoRevisionNivelTec.Pendiente)]
    public async Task Un_requerimiento_que_no_bloquea_el_acceso_tambien_dice_cuando_vence(EstadoRevisionNivelTec? revision)
    {
        var pago = Requisito("Formación en altura") with { CapaPlantilla = "DeContrato", BloqueaAcceso = false };
        _requisitos.Add(pago);
        Asignar(trabajadores: [_asignado]);
        var vence = _hoy.AddDays(10);
        Aceptar(pago, DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(vence)));
        if (revision is { } estado)
            _veredictos.Filas[0] = _veredictos.Filas[0] with { Revisiones = [new RevisionNivelTecDto(pago.RequisitoId, estado, Validada, false)] };

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.BloqueaAcceso.Should().BeFalse();
        fila.EstadoDocumento.Should().BeOneOf(EstadoDocumento.Proximo, EstadoDocumento.Urgente);
        fila.DocumentoVencimiento.Should().Be(vence, "la fecha es la que decide que está por vencer");
    }

    [Theory]
    [InlineData(1, EstadoDocumento.Vencido)]
    [InlineData(4, EstadoDocumento.Vigente)]
    public async Task La_vigencia_del_Validado_aplica_el_plazo_mas_exigente_de_todos_los_niveles(
        int meses, EstadoDocumento estadoEsperado)
    {
        var requisito = Requisito("Formación en altura");
        _requisitos.AddRange([requisito, requisito with
        {
            RequisitoId = Guid.NewGuid(), CapaPlantilla = "PorActividad", VigenciaMeses = 8,
            ModoVigenciaAdicional = "Fija", VigenciaMesesAdicional = meses, ToleranciaDias = 90,
        }]);
        Asignar(trabajadores: [_asignado]);
        var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));
        Veredicto(requisito, documento, EstadoVeredictoTec.Aceptada, Validada);

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.Veredicto!.Estado.Should().Be(EstadoVeredictoTec.Aceptada);
        fila.Niveles.Should().HaveCount(2);
        fila.DocumentoVencimiento.Should().Be(documento.FechaEmision.AddMonths(meses));
        fila.EstadoDocumento.Should().Be(estadoEsperado, "el plazo del contrato vence antes que el documento propio");
        (await Leer(conVeredictos: false)).Should().ContainSingle().Which.DocumentoVencimiento.Should().Be(documento.FechaVencimiento);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_Documento_corregido_conserva_el_veredicto_y_la_vigencia_que_aplica_el_Tenant_TCE(bool cambiaEmision)
    {
        var requisito = Requisito("Formación en altura") with { VigenciaMeses = 4 };
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));
        var evidencia = Aceptar(requisito, documento);

        documento.CorregirVigencia(cambiaEmision ? _hoy.AddMonths(-1) : documento.FechaEmision,
            cambiaEmision ? documento.Vigencia : VigenciaDocumento.VenceEl(_hoy.AddDays(-1)));

        var aptitud = AptitudDelTenantTce(_formacion, evidencia);
        var fila = (await Leer()).Should().ContainSingle().Subject;

        aptitud.Estado.Should().Be(EstadoAptitudInbound.Apto);
        aptitud.Vencimiento.Should().Be(evidencia.FechaEmision.AddMonths(4));
        fila.Veredicto.Should().Be(new VeredictoRequerimientoTecDto(EstadoVeredictoTec.Aceptada, null, Validada, documento.Id));
        fila.DocumentoVencimiento.Should().Be(aptitud.Vencimiento);
        fila.EstadoDocumento.Should().Be(EstadoDocumento.Vigente);
    }

    [Fact]
    public void El_Tenant_TCE_solo_releva_la_evidencia_cuando_acepta_la_sucesora()
    {
        var requisito = Requisito(_formacion.Nombre);
        _requisitos.Add(requisito);
        var anterior = Aceptar(requisito, DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(9))));
        var nueva = EvidenciaInbound.Registrar(
            new(_contrato, anterior.TenantOrigenId, Guid.NewGuid(), Guid.NewGuid()), requisito.TipoDocumentoId,
            new(_asignado.Id, _asignado.Nombre, null), _hoy, _hoy.AddMonths(2),
            false, null, new("nueva.pdf", new string('b', 64)), Guid.NewGuid(), Validada, evidenciaAnteriorId: anterior.Id);

        AptitudDelTenantTce(_formacion, anterior, nueva).Vencimiento.Should().Be(nueva.FechaVencimiento);
        nueva.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Falta una página", Guid.NewGuid(), Rechazada);
        AptitudDelTenantTce(_formacion, anterior, nueva).Vencimiento.Should().Be(anterior.FechaVencimiento);
    }

    [Fact]
    public async Task Dos_evidencias_que_cubren_niveles_distintos_dejan_Apto_al_Tenant_TCE_y_Validado_vigente_al_Tenant_TEC()
    {
        var fija = Requisito("Formación en altura") with { VigenciaMeses = 6 };
        var laPoneElDocumento = fija with
        {
            RequisitoId = Guid.NewGuid(),
            CapaPlantilla = "PorActividad",
            ModoVigencia = "LaPoneElDocumento",
            VigenciaMeses = null,
        };
        _requisitos.AddRange([fija, laPoneElDocumento]);
        Asignar(trabajadores: [_asignado]);
        var recienteSinFecha = DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);
        var antiguoConFecha = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(3)));
        antiguoConFecha.CorregirVigencia(_hoy.AddMonths(-8), antiguoConFecha.Vigencia);
        var reciente = Aceptar(fija, recienteSinFecha);
        var antiguo = Aceptar(fija, antiguoConFecha);

        AptitudDelTenantTce(_formacion, reciente).Causa.Should().Be(CausaNoAptitudInbound.SinFechaDeVencimiento);
        AptitudDelTenantTce(_formacion, antiguo).Causa.Should().Be(CausaNoAptitudInbound.Vencido);
        var aptitud = AptitudDelTenantTce(_formacion, reciente, antiguo);
        var fila = (await Leer()).Should().ContainSingle().Subject;

        aptitud.Estado.Should().Be(EstadoAptitudInbound.Apto);
        aptitud.Vencimiento.Should().Be(antiguo.FechaVencimiento);
        fila.Veredicto.Should().Be(new VeredictoRequerimientoTecDto(EstadoVeredictoTec.Aceptada, null, Validada, antiguoConFecha.Id));
        fila.DocumentoVencimiento.Should().Be(aptitud.Vencimiento);
        fila.EstadoDocumento.Should().Be(EstadoDocumento.Vigente);
    }

    [Fact]
    public async Task La_lectura_de_Inicio_devuelve_el_motivo_sin_registrar_una_referencia_de_subida()
    {
        var requisito = Requisito("Formación en altura");
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));
        Veredicto(requisito, documento, EstadoVeredictoTec.Rechazada, Rechazada, "Falta el sello.");
        var referencias = new ReferenciasCorreccionTec();
        var handler = Handler(referencias: referencias);

        var fila = (await handler.Handle(new ObtenerRequerimientosTecQuery(), default)).Single();
        fila.Veredicto!.MotivoRechazo.Should().Be("Falta el sello.");
        referencias.Buscar(fila.Id).Should().BeNull();

        await handler.Handle(new ObtenerRequerimientosTecQuery(AvisarSinPermiso: true), default);
        referencias.Buscar(fila.Id)!.Original!.DocumentoId.Should().Be(documento.Id);
    }

    [Fact]
    public async Task Con_el_documento_Rechazado_lleva_el_motivo_y_sin_veredicto_queda_pendiente_de_validar()
    {
        var requisito = Requisito("Formación en altura");
        _requisitos.Add(requisito);
        var otro = Trabajador.DeEmpresa(_propia.Id, "Marta", "Ruiz", "11111111H");
        _trabajadores.ListaTrabajadores.Add(otro);
        Asignar(trabajadores: [_asignado, otro]);
        var rechazado = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));
        DocumentoDe(otro, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(3)));
        Veredicto(requisito, rechazado, EstadoVeredictoTec.Rechazada, Rechazada, "El escaneo no se lee.");

        var filas = await Leer();

        filas.Single(f => f.SujetoId == _asignado.Id).Veredicto.Should().Be(
            new VeredictoRequerimientoTecDto(EstadoVeredictoTec.Rechazada, "El escaneo no se lee.", Rechazada, rechazado.Id));
        filas.Single(f => f.SujetoId == otro.Id).Veredicto.Should().BeNull("el Tenant TCE no ha visto ese documento");
    }

    [Theory]
    [InlineData(EstadoVeredictoTec.Rechazada, CausaRechazoEvidenciaInbound.Incompleto, true)]
    [InlineData(EstadoVeredictoTec.Rechazada, CausaRechazoEvidenciaInbound.Otro, false)]
    [InlineData(EstadoVeredictoTec.Rechazada, null, false)]
    [InlineData(EstadoVeredictoTec.Aceptada, CausaRechazoEvidenciaInbound.Incompleto, false)]
    public async Task Solo_el_rechazo_con_causa_visible_Incompleto_se_distingue_en_el_requerimiento(
        EstadoVeredictoTec estado, CausaRechazoEvidenciaInbound? causa, bool esIncompleto)
    {
        var requisito = Requisito("Formación en altura");
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));
        const string motivo = "Incompleto. Falta la segunda página.";
        _veredictos.Filas.Add(new VeredictoTecDto(requisito.ContratoAccesoId, documento.Id, requisito.TipoDocumentoId,
            estado, causa, motivo, Rechazada, documento.FechaEmision, documento.FechaVencimiento, TipoTceAdmiteTolerancia: false));

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.Veredicto.Should().Be(new VeredictoRequerimientoTecDto(estado,
            estado == EstadoVeredictoTec.Rechazada ? motivo : null, Rechazada, documento.Id, esIncompleto));
    }

    [Fact]
    public async Task Un_rechazo_de_salud_sin_motivo_llega_como_Rechazado_sin_motivo()
    {
        var requisito = Requisito("Formación en altura");
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));
        // La función calla la causa y el motivo de una evidencia de salud: llega el estado y la fecha.
        _veredictos.Filas.Add(new VeredictoTecDto(requisito.ContratoAccesoId, documento.Id, requisito.TipoDocumentoId,
            EstadoVeredictoTec.Rechazada, null, null, Rechazada, documento.FechaEmision, documento.FechaVencimiento,
            TipoTceAdmiteTolerancia: false));

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.Veredicto.Should().Be(new VeredictoRequerimientoTecDto(EstadoVeredictoTec.Rechazada, null, Rechazada, documento.Id));
    }

    [Fact]
    public async Task La_aceptacion_se_conserva_hasta_aceptar_una_sucesora_del_mismo_contrato_y_tipo()
    {
        var requisito = Requisito("Formación en altura");
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));
        Veredicto(requisito, documento, EstadoVeredictoTec.Aceptada, Validada, contrato: Guid.NewGuid());
        Veredicto(requisito, documento, EstadoVeredictoTec.Aceptada, Validada, tipo: Guid.NewGuid());
        (await Leer()).Single().Veredicto.Should().BeNull();
        var sustituido = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(9)));
        Veredicto(requisito, sustituido, EstadoVeredictoTec.Aceptada, Validada);
        sustituido.SustituirPor(documento, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        sustituido.EstaSustituido.Should().BeTrue("control: la sustitución quedó hecha antes de leer");

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.Veredicto!.DocumentoOrigenId.Should().Be(sustituido.Id);
        fila.DocumentosVigentes.Should().Be(1);
        fila.DocumentoVencimiento.Should().Be(_hoy.AddMonths(9));
        fila.OriginalParaCotejo!.DocumentoId.Should().Be(documento.Id);
        Veredicto(requisito, documento, EstadoVeredictoTec.Rechazada, Rechazada, "Firma ilegible", anterior: sustituido.Id);
        var rechazada = (await Leer()).Single();
        rechazada.Veredicto.Should().Be(fila.Veredicto);
        rechazada.OriginalParaCotejo!.Rechazo.Should().NotBeNull();
        var tarea = ObtenerPlanDocumentalTecQueryHandler.Componer(_contrato, [rechazada], Panorama())!
            .Sujetos.Single().Requerimientos.Single();
        tarea.Tarea.Should().Be(TareaDocumentalTec.Corregir);
        tarea.MotivoRechazo.Should().Be("Firma ilegible");
        rechazada.DocumentoVencimiento.Should().Be(fila.DocumentoVencimiento);
        documento.CorregirVigencia(documento.FechaEmision, VigenciaDocumento.VenceEl(_hoy.AddDays(-1)));
        var vencida = ObtenerPlanDocumentalTecQueryHandler.Componer(_contrato, await Leer(), Panorama())!
            .Sujetos.Single().Requerimientos.Single();
        vencida.Tarea.Should().Be(TareaDocumentalTec.Corregir);
        vencida.MotivoRechazo.Should().Be("Firma ilegible");
        vencida.OriginalParaCorreccion!.DocumentoId.Should().Be(documento.Id);
        vencida.AdmiteSubida.Should().BeTrue();

        var ultimo = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(2)));
        documento.SustituirPor(ultimo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        var pendiente = (await Leer()).Single();
        pendiente.Veredicto.Should().Be(fila.Veredicto);
        pendiente.RechazoSustituta.Should().BeNull();
        Veredicto(requisito, ultimo, EstadoVeredictoTec.Aceptada, Validada, anterior: sustituido.Id);
        var aceptada = (await Leer()).Single();
        aceptada.Veredicto!.DocumentoOrigenId.Should().Be(ultimo.Id);
        aceptada.DocumentoVencimiento.Should().Be(_hoy.AddMonths(2), "la nueva aceptación sustituye incluso una vigencia más larga");

        // Control de la fuente: las mismas versiones locales no pueden inventar un enlace ausente en la evidencia.
        _veredictos.Anteriores[ultimo.Id] = null;
        var sinEnlace = (await Leer()).Single();
        sinEnlace.Veredicto!.DocumentoOrigenId.Should().Be(sustituido.Id);
        sinEnlace.OtroOriginalVigente.Should().BeTrue("la última versión no es la que enseña la fila");
        var siguiente = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(3)));
        ultimo.SustituirPor(siguiente, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        var pendienteSinEnlace = (await Leer()).Single();
        pendienteSinEnlace.PendienteDeValidacion!.DocumentoId.Should().Be(siguiente.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Solo_un_pendiente_de_la_cadena_explicita_sustituye_al_aceptado(bool enlazado)
    {
        var requisito = Requisito("Formación en altura");
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        var aceptado = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));
        Veredicto(requisito, aceptado, EstadoVeredictoTec.Aceptada, Validada);
        (await Leer()).Single().OriginalParaCotejo!.DocumentoId.Should().Be(aceptado.Id, "subir sobre el propio aceptado lo sustituye");

        var nuevo = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(9)));
        if (enlazado)
            aceptado.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        else
            aceptado.CorregirVigencia(aceptado.FechaEmision, VigenciaDocumento.VenceEl(_hoy.AddDays(-1)));

        var fila = (await Leer()).Single();

        fila.Veredicto!.DocumentoOrigenId.Should().Be(aceptado.Id);
        fila.PendienteDeValidacion!.DocumentoId.Should().Be(nuevo.Id, "control: en los dos casos hay un pendiente distinto del aceptado");

        Veredicto(requisito, nuevo, EstadoVeredictoTec.Rechazada, Rechazada, "Falta firma", anterior: enlazado ? aceptado.Id : null);
        var rechazada = (await Leer()).Single();
        rechazada.Veredicto.Should().Be(fila.Veredicto);
        (enlazado ? rechazada.RechazoSustituta : rechazada.RechazoIndependiente)!.MotivoRechazo.Should().Be("Falta firma");
        (enlazado ? rechazada.RechazoIndependiente : rechazada.RechazoSustituta).Should().BeNull();
        if (!enlazado)
            return;

        nuevo.CorregirVigencia(nuevo.FechaEmision, VigenciaDocumento.VenceEl(_hoy.AddDays(-1)));
        var caducada = (await Leer()).Single();
        caducada.DocumentosVigentes.Should().Be(0);
    }

    [Fact]
    public async Task La_aceptacion_de_baja_cuenta_sin_ofrecer_el_original_y_respeta_el_corte()
    {
        var requisito = Requisito(_formacion.Nombre);
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        var a = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(9)));
        var b = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(2)));
        a.SustituirPor(b, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        Veredicto(requisito, a, EstadoVeredictoTec.Aceptada, Validada);
        Veredicto(requisito, b, EstadoVeredictoTec.Aceptada, Validada.AddDays(1), anterior: a.Id);
        _documentos.ListaDocumentos.Remove(b);
        _veredictos.Bajas[b.Id] = new(b.TipoDocumentoId, b.TrabajadorId, null, b.CreadoEnUtc);

        var fila = (await Leer()).Single();
        fila.DocumentoVencimiento.Should().Be(b.FechaVencimiento);
        fila.DocumentosVigentes.Should().Be(0);
        fila.OriginalParaCotejo.Should().BeNull();
        _documentos.ListaDocumentos.Remove(a);
        (await Leer()).Single().Veredicto!.DocumentoOrigenId.Should().Be(b.Id);

        _requisitos[0] = requisito with
        {
            TratamientoReingreso = TratamientoRequisitosReingreso.Limpiar,
            ReingresoEnUtc = b.CreadoEnUtc.AddMinutes(1)
        };
        (await Leer()).Single().Veredicto.Should().BeNull();
    }

    [Fact]
    public async Task La_renovacion_coteja_la_aceptacion_observada_aunque_ambas_esten_vencidas()
    {
        var requisito = Requisito(_formacion.Nombre) with { VigenciaMeses = 1 };
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        var a = DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);
        var b = DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);
        a.SustituirPor(b, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        Veredicto(requisito, a, EstadoVeredictoTec.Aceptada, Validada);
        var vista = (await Leer()).Single().OriginalParaCotejo!;
        Veredicto(requisito, b, EstadoVeredictoTec.Aceptada, Validada.AddDays(1), anterior: a.Id);
        var actual = (await Leer()).Single().OriginalParaCotejo!;
        vista.DocumentoId.Should().Be(b.Id);
        actual.Version.Should().Be(vista.Version);
        vista.EsRenovacion.Should().BeTrue();
        actual.EsRenovacion.Should().BeTrue();
        actual.Should().NotBe(vista);
    }

    [Fact]
    public async Task El_plan_conserva_el_rechazo_de_la_unica_sustituta_sin_sustituir_otro_original()
    {
        var requisito = Requisito("Formación en altura");
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        var a = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(9)));
        var b = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(2)));
        a.SustituirPor(b, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        Veredicto(requisito, a, EstadoVeredictoTec.Aceptada, Validada);
        Veredicto(requisito, b, EstadoVeredictoTec.Rechazada, Rechazada, "Falta firma", anterior: a.Id);
        DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);
        foreach (var vencida in new[] { false, true })
        {
            if (vencida)
                b.CorregirVigencia(b.FechaEmision, VigenciaDocumento.VenceEl(_hoy.AddDays(-1)));
            var fila = (await Leer()).Single();
            fila.Veredicto!.DocumentoOrigenId.Should().Be(a.Id);
            var tarea = ObtenerPlanDocumentalTecQueryHandler.Componer(_contrato, [fila], Panorama())!
                .Sujetos.Single().Requerimientos.Single();
            tarea.Tarea.Should().Be(TareaDocumentalTec.Corregir);
            tarea.MotivoRechazo.Should().Be("Falta firma");
            tarea.MotivoBloqueoSubida.Should().Be(vencida
                ? MotivoBloqueoSubidaTec.SustitutaRechazadaConOtroOriginal
                : MotivoBloqueoSubidaTec.VariosOriginalesVigentes);
            tarea.AdmiteSubida.Should().BeFalse();
            tarea.OriginalParaCorreccion.Should().BeNull();
        }
    }

    [Fact]
    public async Task Un_documento_vigente_Aceptado_gana_al_efectivo_Rechazado_y_da_su_propia_vigencia()
    {
        var requisito = Requisito("Formación en altura");
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        var aceptado = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(2)));
        var efectivo = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(8)));
        Veredicto(requisito, aceptado, EstadoVeredictoTec.Aceptada, Validada);
        Veredicto(requisito, efectivo, EstadoVeredictoTec.Rechazada, Rechazada, "Falta la firma.");

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.Veredicto!.Estado.Should().Be(EstadoVeredictoTec.Aceptada, "como en la aptitud del Tenant TCE, vale cualquier Aceptado vigente");
        fila.DocumentoVencimiento.Should().Be(_hoy.AddMonths(2), "la vigencia es la del documento validado");
        fila.DocumentosVigentes.Should().Be(2);
        fila.PendienteDeValidacion.Should().BeNull();
    }

    [Fact]
    public async Task Una_evidencia_Aceptada_vencida_no_oculta_el_rechazo_del_Documento_posterior()
    {
        var requisito = Requisito("Formación en altura");
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        var anterior = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddDays(-1)));
        anterior.CorregirVigencia(_hoy.AddMonths(-3), anterior.Vigencia);
        Veredicto(requisito, anterior, EstadoVeredictoTec.Aceptada, Validada);
        var posterior = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));
        const string motivo = "Falta el sello de la entidad.";
        Veredicto(requisito, posterior, EstadoVeredictoTec.Rechazada, Rechazada, motivo);

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.DocumentosVigentes.Should().Be(1);
        fila.Veredicto.Should().Be(new VeredictoRequerimientoTecDto(EstadoVeredictoTec.Rechazada, motivo, Rechazada, posterior.Id));
    }

    [Fact]
    public async Task Una_evidencia_Aceptada_vencida_muestra_su_vigencia_y_sin_veredictos_no_se_leen()
    {
        var requisito = Requisito("Formación en altura");
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        var vencido = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddDays(-1)));
        Veredicto(requisito, vencido, EstadoVeredictoTec.Aceptada, Validada);

        var fila = (await Leer()).Should().ContainSingle().Subject;
        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeSubir);
        fila.Veredicto!.Estado.Should().Be(EstadoVeredictoTec.Aceptada);
        fila.EstadoDocumento.Should().Be(EstadoDocumento.Vencido);

        var vigente = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));
        Veredicto(requisito, vigente, EstadoVeredictoTec.Aceptada, Validada);
        var llamadas = _veredictos.Llamadas;
        (await Leer(conVeredictos: false)).Should().ContainSingle().Which.Veredicto.Should().BeNull();
        _veredictos.Llamadas.Should().Be(llamadas, "sin veredictos la Query no llama a la lectura inversa");
        (await Leer()).Should().ContainSingle().Which.Veredicto!.Estado.Should().Be(EstadoVeredictoTec.Aceptada, "control");
    }

    [Fact]
    public async Task Cruza_cada_requisito_con_cada_Trabajador_asignado_y_su_documento_vigente_propio()
    {
        _requisitos.Add(Requisito("Formación en altura"));
        _requisitos.Add(Requisito("Formación individual", capa: "PorPuesto"));
        var otro = Trabajador.DeEmpresa(_propia.Id, "Marta", "Ruiz", "11111111H");
        _trabajadores.ListaTrabajadores.Add(otro);
        Asignar(trabajadores: [_asignado, otro]);
        var original = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));

        var filas = await Leer();

        filas.Should().HaveCount(2);
        var conDocumento = filas.Single(f => f.SujetoId == _asignado.Id);
        conDocumento.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeValidar);
        conDocumento.EstadoDocumento.Should().Be(EstadoDocumento.Vigente);
        conDocumento.DocumentoVencimiento.Should().Be(_hoy.AddMonths(6));
        conDocumento.DocumentosVigentes.Should().Be(1);
        conDocumento.PendienteDeValidacion.Should().Be(new OriginalParaCorreccionTec(original.Id, original.Version));
        (await Leer(conVeredictos: false)).Single(f => f.SujetoId == _asignado.Id).PendienteDeValidacion.Should().BeNull();
        conDocumento.Sujeto.Should().Be(SujetoRequerimientoTec.Trabajador);
        conDocumento.SujetoNombre.Should().Be("Luis Gómez Ara");
        conDocumento.EmpresaNombre.Should().Be("Montajes Moncayo S.L.");
        conDocumento.TipoDocumentoNombre.Should().Be("Formación en altura");
        conDocumento.ClienteEmpresarialNombre.Should().Be("Logística Delta Sur S.A.");
        conDocumento.ContratoAccesoId.Should().Be(_contrato);

        var sinDocumento = filas.Single(f => f.SujetoId == otro.Id);
        sinDocumento.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeSubir);
        sinDocumento.AdmiteSubida.Should().BeTrue();
        sinDocumento.PendienteDeValidacion.Should().BeNull();
        sinDocumento.EstadoDocumento.Should().BeNull();
        sinDocumento.DocumentosVigentes.Should().Be(0);
    }

    [Fact]
    public async Task El_requerimiento_de_un_Trabajador_de_una_Empresa_subcontratista_lleva_esa_Empresa_empleadora()
    {
        _requisitos.Add(Requisito("Formación en altura"));
        var subcontratista = Empresa.CrearComoSubcontrata("Andamios Ribera S.L.", cif: null, nivelServicio: "Gestionada");
        var nuria = Trabajador.DeSubcontrata(subcontratista.Id, "Nuria", "Lasa Vidal", "11111111H");
        _empresas.ListaEmpresas.Add(subcontratista);
        _trabajadores.ListaTrabajadores.Add(nuria);
        Asignar(trabajadores: [nuria]);

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.SujetoId.Should().Be(nuria.Id);
        fila.EmpresaNombre.Should().Be("Andamios Ribera S.L.");
    }

    [Fact]
    public async Task Un_requisito_incluido_en_el_contrato_se_pide_como_los_de_plantilla()
    {
        // Segundo corte de X-2: el nivel de un «Incluir» llega con el id del ajuste y la capa de exigencia del contrato.
        var incluido = Requisito("Formación en altura", capa: RequisitoTecDto.CapaExigenciaContrato);
        _requisitos.Add(incluido);
        Asignar(trabajadores: [_asignado]);
        DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.TipoDocumentoId.Should().Be(incluido.TipoDocumentoId);
        fila.Niveles.Should().Equal(new NivelRequerimientoTecDto(incluido.RequisitoId, RequisitoTecDto.CapaExigenciaContrato, "GeneralTec"));
        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeValidar);
        fila.Id.Should().Be(IdRequerimientoTec.De(_contrato, incluido.TipoDocumentoId, SujetoRequerimientoTec.Trabajador, _asignado.Id));
    }

    [Fact]
    public async Task Dos_niveles_del_mismo_tipo_dan_un_solo_requerimiento_con_lo_mas_exigente_de_cada_uno()
    {
        // Clave por tipo (2026-12-03) y R-2: un nivel de Centro que no bloquea y uno de Actividad que sí, del mismo tipo del
        // Tenant TCE, son un requerimiento que bloquea, con los dos criterios y solo el equivalente común a los dos.
        ActivarEquivalencias();
        var centro = Requisito("Formación en altura", capa: "DeCentro") with
        {
            BloqueaAcceso = false,
            Criterio = "Curso de 8 horas",
            TiposEquivalentesNombres = ["Curso de altura", "Formación PRL"],
        };
        var actividad = centro with
        {
            RequisitoId = Guid.NewGuid(),
            CapaPlantilla = "PorActividad",
            BloqueaAcceso = true,
            Criterio = "Con prácticas",
            TiposEquivalentesNombres = ["Formación PRL"],
        };
        var incluido = centro with
        {
            RequisitoId = Guid.NewGuid(),
            CapaPlantilla = RequisitoTecDto.CapaExigenciaContrato,
            BloqueaAcceso = false,
            Criterio = "Curso de 8 horas",
            TiposEquivalentesNombres = ["Formación PRL"],
        };
        _requisitos.AddRange([incluido, centro, actividad]);
        Asignar(trabajadores: [_asignado]);
        DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.TipoDocumentoId.Should().Be(centro.TipoDocumentoId);
        fila.Niveles.Select(n => n.CapaPlantilla).Should().Equal(
            ["PorActividad", "DeCentro", RequisitoTecDto.CapaExigenciaContrato], "el orden de la resolución por capas");
        fila.Niveles.Select(n => n.RequisitoId).Should().Equal(actividad.RequisitoId, centro.RequisitoId, incluido.RequisitoId);
        fila.BloqueaAcceso.Should().BeTrue("bloquea si bloquea cualquiera de los niveles");
        fila.Criterio.Should().Be("Con prácticas · Curso de 8 horas");
        fila.TiposEquivalentesNombres.Should().Equal("Formación PRL");
        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeValidar, "un documento cubre los tres niveles");
        fila.DocumentosVigentes.Should().Be(1);
        fila.Id.Should().Be(IdRequerimientoTec.De(_contrato, centro.TipoDocumentoId, SujetoRequerimientoTec.Trabajador, _asignado.Id));
    }

    [Fact]
    public async Task Dos_niveles_de_Empresa_del_mismo_tipo_dan_un_solo_requerimiento()
    {
        var centro = Requisito("Seguro de responsabilidad civil", entidad: "Empresa") with { BloqueaAcceso = false };
        _requisitos.AddRange([centro, centro with { RequisitoId = Guid.NewGuid(), CapaPlantilla = "ExigenciasClienteEmpresarial", BloqueaAcceso = true }]);

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.Sujeto.Should().Be(SujetoRequerimientoTec.Empresa);
        fila.Niveles.Should().HaveCount(2);
        fila.BloqueaAcceso.Should().BeTrue();
    }

    [Fact]
    public async Task La_fusion_coincide_con_la_resolucion_por_capas_en_clave_orden_de_niveles_y_bloqueo()
    {
        // La Query vuelve a calcular en C# lo que ya decide ResolucionRequisitosPorCapas (clave contrato de acceso y tipo, orden
        // de los niveles por capa y después por id, bloqueo si bloquea alguno). Aquí la misma entrada pasa por las dos rutas y se
        // comparan; las filas de la Query entran en el orden inverso al esperado para que no valga el orden de llegada.
        var otroContrato = Guid.NewGuid();
        var otroTipo = new TipoDocumento("Prevención de riesgos", null, false, 3, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        var atributos = new AtributosRequisito(
            OrigenRequisito.PropioTenant, ModoVigenciaRequisito.SinVencimiento, VigenciaMeses: null, ToleranciaDias: null,
            BloqueaAcceso: false, Criterio: null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
            AmbitoDocumentoRequisito.GeneralTec);
        var capas = new List<RequisitoEnCapa>();
        var niveles = new List<(TipoDocumento Tipo, Guid RequisitoId, string Capa, bool Bloquea)>();

        void Nivel(TipoPlantillaRequisitos capa, TipoDocumento tipo, bool bloquea)
        {
            var requisito = PlantillaRequisitos.ParaCentro(Guid.NewGuid())
                .AnadirRequisito(tipo, null, atributos with { BloqueaAcceso = bloquea });
            capas.Add(new RequisitoEnCapa(requisito, capa));
            niveles.Add((tipo, requisito.Id, capa.ToString(), bloquea));
        }

        // Cinco niveles de un tipo (dos de la misma capa, para el desempate por id; solo bloquea el último de la ordenación) y dos
        // de otro tipo que no bloquea.
        Nivel(TipoPlantillaRequisitos.ExigenciasClienteEmpresarial, _formacion, bloquea: true);
        Nivel(TipoPlantillaRequisitos.DeCentro, _formacion, bloquea: false);
        Nivel(TipoPlantillaRequisitos.DeCentro, _formacion, bloquea: false);
        Nivel(TipoPlantillaRequisitos.PorActividad, _formacion, bloquea: false);
        Nivel(TipoPlantillaRequisitos.PorRiesgo, _formacion, bloquea: false);
        Nivel(TipoPlantillaRequisitos.DeCentro, otroTipo, bloquea: false);
        Nivel(TipoPlantillaRequisitos.PorActividad, otroTipo, bloquea: false);
        // Un «Incluir» solo del primer contrato de acceso: su nivel va el último.
        var incluir = AjusteRequisitoContrato.Incluir(
            _contrato, _formacion,
            new AtributosInclusionRequisito(
                ModoVigenciaRequisito.SinVencimiento, null, null, false, TiposContratacion.Todos, false, null,
                AmbitoDocumentoRequisito.GeneralTec),
            "Lo pide la dirección de la obra", Guid.NewGuid(), _hoy, null, _hoy);

        IReadOnlyList<RequisitoEfectivo> Dominio(Guid contrato) =>
            ResolucionRequisitosPorCapas.Resolver(
                capas, contrato, null, [], [], [incluir], EntidadRequisito.Trabajador, _asignado.Id, null, _hoy);

        static Guid IdDe(NivelExigido nivel, AjusteRequisitoContrato ajuste) => nivel.Requisito?.Id ?? ajuste.Id;

        RequisitoTecDto Fila(Guid contrato, TipoDocumento tipo, Guid requisitoId, string capa, bool bloquea) =>
            Requisito(tipo.Nombre, contrato: contrato, capa: capa) with
            {
                TipoDocumentoId = tipo.Id,
                RequisitoId = requisitoId,
                BloqueaAcceso = bloquea,
            };

        var contratos = new[] { _contrato, otroContrato };
        var posicion = contratos.SelectMany(c => Dominio(c).SelectMany(e =>
                e.Niveles.Select((n, i) => (Clave: (c, IdDe(n, incluir)), Posicion: i))))
            .ToDictionary(p => p.Clave, p => p.Posicion);
        var entrada = contratos
            .SelectMany(c => niveles.Select(n => Fila(c, n.Tipo, n.RequisitoId, n.Capa, n.Bloquea)))
            .Append(Fila(_contrato, _formacion, incluir.Id, RequisitoTecDto.CapaExigenciaContrato, bloquea: false))
            .OrderByDescending(r => posicion[(r.ContratoAccesoId, r.RequisitoId)]);
        _requisitos.AddRange(entrada);
        Asignar(contrato: otroContrato, trabajadores: [_asignado]);
        Asignar(trabajadores: [_asignado]);

        var filas = await Leer();

        foreach (var contrato in contratos)
        {
            var efectivos = Dominio(contrato);
            var delContrato = filas.Where(f => f.ContratoAccesoId == contrato).ToList();
            efectivos.Should().HaveCount(2);
            efectivos.Single(e => e.TipoDocumentoId == _formacion.Id).BloqueaAcceso.Should().BeTrue("la resolución por capas bloquea");
            delContrato.Select(f => f.TipoDocumentoId).Should().BeEquivalentTo(efectivos.Select(e => e.TipoDocumentoId), "misma clave");
            foreach (var efectivo in efectivos)
            {
                var fila = delContrato.Single(f => f.TipoDocumentoId == efectivo.TipoDocumentoId);
                fila.Niveles.Select(n => n.RequisitoId).Should().Equal(
                    efectivo.Niveles.Select(n => IdDe(n, incluir)), "mismo orden de niveles que la resolución por capas");
                fila.BloqueaAcceso.Should().Be(efectivo.BloqueaAcceso, "bloquea si bloquea alguno, como la resolución por capas");
            }
        }
    }

    [Fact]
    public async Task Un_No_aplica_quita_su_nivel_a_ese_Trabajador_antes_de_fusionar()
    {
        // El nivel que bloquea tiene «No aplica» para _asignado: a él solo le queda el otro, que no bloquea. Al otro Trabajador
        // le siguen contando los dos.
        var otro = Trabajador.DeEmpresa(_propia.Id, "Marta", "Ruiz", "11111111H");
        _trabajadores.ListaTrabajadores.Add(otro);
        var centro = Requisito("Formación en altura") with { BloqueaAcceso = false };
        var actividad = centro with
        {
            RequisitoId = Guid.NewGuid(),
            CapaPlantilla = "PorActividad",
            BloqueaAcceso = true,
            Criterio = "Con prácticas",
            NoAplicaSujetoIds = [_asignado.Id],
        };
        _requisitos.AddRange([centro, actividad]);
        Asignar(trabajadores: [_asignado, otro]);

        var filas = await Leer();

        var conNoAplica = filas.Single(f => f.SujetoId == _asignado.Id);
        conNoAplica.Niveles.Select(n => n.RequisitoId).Should().Equal(centro.RequisitoId);
        conNoAplica.BloqueaAcceso.Should().BeFalse("el nivel que bloqueaba no se le pide");
        conNoAplica.Criterio.Should().Be("Certificado vigente");
        var sinNoAplica = filas.Single(f => f.SujetoId == otro.Id);
        sinNoAplica.Niveles.Should().HaveCount(2);
        sinNoAplica.BloqueaAcceso.Should().BeTrue();
    }

    [Fact]
    public async Task El_nivel_especifico_tambien_bloquea_al_fusionar_modalidades_distintas()
    {
        var centro = Requisito("Formación en altura") with { BloqueaAcceso = false };
        var extranjero = centro with
        {
            RequisitoId = Guid.NewGuid(),
            CapaPlantilla = "PorRiesgo",
            BloqueaAcceso = true,
            AmbitoDocumento = "EspecificoTce",
            TiposContratacion = (int)TiposContratacion.Extranjero,
        };
        _requisitos.AddRange([centro, extranjero]);
        Asignar(trabajadores: [_asignado]);
        DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.Niveles.Select(n => n.RequisitoId).Should().BeEquivalentTo([centro.RequisitoId, extranjero.RequisitoId]);
        fila.BloqueaAcceso.Should().BeTrue();
        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeSubir);
        fila.AdmiteSubida.Should().BeTrue();
        fila.DestinoPropuesto!.TenantTceId.Should().Be(_tenantTce);
    }

    [Fact]
    public async Task Si_un_nivel_fusionado_pide_un_documento_especifico_el_documento_general_no_cubre_el_requerimiento()
    {
        var centro = Requisito("Formación en altura");
        _requisitos.AddRange([centro, centro with { RequisitoId = Guid.NewGuid(), CapaPlantilla = "PorRiesgo", AmbitoDocumento = "EspecificoCentro" }]);
        Asignar(trabajadores: [_asignado]);
        DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeSubir, "R-2: gana lo más exigente");
        fila.AdmiteSubida.Should().BeTrue();
        fila.DestinoPropuesto!.TenantTceId.Should().Be(_tenantTce);
        fila.Niveles.Select(n => n.AmbitoDocumento).Should().Equal("EspecificoCentro", "GeneralTec");
    }

    [Fact]
    public async Task Con_la_asignacion_rechazada_no_se_ve_el_requerimiento_ni_su_veredicto_aunque_otro_contrato_la_confirme()
    {
        var requisito = Requisito("Formación en altura");
        var otroContrato = Guid.NewGuid();
        _requisitos.AddRange([requisito, requisito with { ContratoAccesoId = otroContrato }]);
        Asignar(trabajadores: [_asignado]);
        Asignar(contrato: otroContrato, trabajadores: [_asignado]);
        _asignaciones.FijarEstado(_contrato, _asignado.Id, EstadoAsignacionTrabajadorContrato.Rechazada);
        _asignaciones.FijarEstado(otroContrato, _asignado.Id, EstadoAsignacionTrabajadorContrato.Confirmada);
        var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));
        Veredicto(requisito, documento, EstadoVeredictoTec.Aceptada, Validada);

        var fila = (await Leer()).Should().ContainSingle().Which;

        fila.ContratoAccesoId.Should().Be(otroContrato);
        fila.Veredicto.Should().BeNull();
    }

    [Fact]
    public async Task Tipos_distintos_y_el_mismo_tipo_en_otro_contrato_siguen_saliendo_por_separado()
    {
        var otroContrato = Guid.NewGuid();
        var formacion = Requisito("Formación en altura");
        var otroTipo = Requisito("Formación en altura", capa: "PorActividad");
        _requisitos.AddRange([formacion, otroTipo, formacion with { ContratoAccesoId = otroContrato }]);
        Asignar(trabajadores: [_asignado]);
        Asignar(contrato: otroContrato, trabajadores: [_asignado]);

        var filas = await Leer();

        filas.Should().HaveCount(3).And.OnlyContain(f => f.Niveles.Count == 1);
        filas.Select(f => f.Id).Should().OnlyHaveUniqueItems();
        filas.Where(f => f.ContratoAccesoId == _contrato).Select(f => f.TipoDocumentoId)
            .Should().BeEquivalentTo([formacion.TipoDocumentoId, otroTipo.TipoDocumentoId]);
    }

    [Fact]
    public async Task Al_retirar_la_equivalencia_reaparece_la_falta_sin_duplicar_la_peticion()
    {
        ActivarEquivalencias();
        _requisitos.Add(Requisito("Curso de trabajos en altura") with { TiposEquivalentesNombres = ["Formación en altura"] });
        Asignar(trabajadores: [_asignado]);
        DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.TiposEquivalentesNombres.Should().Equal("Formación en altura");
        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeValidar);
        fila.DocumentosVigentes.Should().Be(1);

        _requisitos[0] = _requisitos[0] with { TiposEquivalentesNombres = [] };
        fila = (await Leer()).Should().ContainSingle().Subject;
        fila.TipoQueCubreNombre.Should().BeNull();
        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeSubir);
        fila.EstadoDocumento.Should().BeNull();
        fila.DocumentosVigentes.Should().Be(0);
    }

    [Fact]
    public async Task Sin_equivalencias_la_fila_lleva_la_lista_vacia()
    {
        _requisitos.Add(Requisito("Formación en altura"));
        Asignar(trabajadores: [_asignado]);

        (await Leer()).Should().ContainSingle().Which.TiposEquivalentesNombres.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public async Task Un_Trabajador_no_asignado_no_aparece()
    {
        _requisitos.Add(Requisito("Formación en altura"));
        Asignar(trabajadores: [_asignado]);
        DocumentoDe(_noAsignado, _formacion, VigenciaDocumento.NoCaduca);

        var filas = await Leer();

        filas.Select(f => f.SujetoId).Should().Equal(_asignado.Id);
    }

    [Fact]
    public async Task Un_requisito_solo_de_Extranjero_tambien_se_pide_al_Trabajador_por_cuenta_ajena()
    {
        _requisitos.Add(Requisito("Permiso de trabajo y residencia", contrataciones: TiposContratacion.Extranjero));
        _asignado.TipoContratacion.Should().Be(TipoContratacion.CuentaAjena);
        Asignar(trabajadores: [_asignado]);

        (await Leer()).Should().ContainSingle().Which.SujetoId.Should().Be(_asignado.Id);
    }

    [Fact]
    public async Task Un_requisito_solo_de_Autonomo_se_pide_a_las_dos_modalidades()
    {
        _requisitos.Add(Requisito("Formación en altura", contrataciones: TiposContratacion.Autonomo));
        var autonomo = Trabajador.DeEmpresa(_propia.Id, "Marta", "Ruiz", "11111111H");
        autonomo.CambiarTipoContratacion(TipoContratacion.Autonomo);
        _trabajadores.ListaTrabajadores.Add(autonomo);
        Asignar(trabajadores: [_asignado, autonomo]);

        var filas = await Leer();

        filas.Select(f => f.SujetoId).Should().BeEquivalentTo([_asignado.Id, autonomo.Id]);
    }

    [Fact]
    public async Task Un_requisito_de_Extranjero_se_pide_al_Trabajador_extranjero_con_su_estado()
    {
        _requisitos.Add(Requisito("Permiso de trabajo y residencia", contrataciones: TiposContratacion.Extranjero));
        var extranjero = Trabajador.DeEmpresa(_propia.Id, "Marta", "Ruiz", "11111111H");
        extranjero.CambiarTipoContratacion(TipoContratacion.Extranjero);
        _trabajadores.ListaTrabajadores.Add(extranjero);
        Asignar(trabajadores: [_asignado, extranjero]);

        var filas = await Leer();
        filas.Select(f => f.SujetoId).Should().BeEquivalentTo([_asignado.Id, extranjero.Id]);
        var fila = filas.Single(f => f.SujetoId == extranjero.Id);
        fila.BloqueaAcceso.Should().BeTrue();
        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeSubir);
    }

    [Fact]
    public async Task Una_mascara_sin_el_bit_Extranjero_tambien_se_pide_al_Trabajador_extranjero()
    {
        // 7 es lo que la migración TraduceExtranjeroAModeloDeContratacion deja en un requisito de Trabajador «solo a
        // nacionales»: cuenta ajena, autónomo y voluntario, sin Extranjero.
        _requisitos.Add(Requisito("Formación en altura",
            contrataciones: TiposContratacion.CuentaAjena | TiposContratacion.Autonomo | TiposContratacion.Voluntario,
            sePideA: "Nacionales"));
        var extranjero = Trabajador.DeEmpresa(_propia.Id, "Marta", "Ruiz", "11111111H");
        extranjero.CambiarTipoContratacion(TipoContratacion.Extranjero);
        _trabajadores.ListaTrabajadores.Add(extranjero);
        Asignar(trabajadores: [_asignado, extranjero]);

        var filas = await Leer();

        filas.Select(f => f.SujetoId).Should().BeEquivalentTo([_asignado.Id, extranjero.Id]);
    }

    [Theory]
    [InlineData("Nacionales")]
    [InlineData("Extranjeros")]
    public async Task SePideA_no_se_lee_en_el_Trabajador_cuando_contradice_la_mascara(string sePideA)
    {
        // La máscara 15 (Todos) incluye al Trabajador por cuenta ajena y al extranjero. Un «Se pide a» guardado como
        // «Nacionales» o «Extranjeros» (por ejemplo, tras añadir el bit Extranjero desde la pantalla) no recorta a nadie:
        // en el Trabajador manda solo la máscara (#2338).
        _requisitos.Add(Requisito("Formación en altura", contrataciones: TiposContratacion.Todos, sePideA: sePideA));
        var extranjero = Trabajador.DeEmpresa(_propia.Id, "Marta", "Ruiz", "11111111H");
        extranjero.CambiarTipoContratacion(TipoContratacion.Extranjero);
        _trabajadores.ListaTrabajadores.Add(extranjero);
        Asignar(trabajadores: [_asignado, extranjero]);

        var filas = await Leer();

        filas.Select(f => f.SujetoId).Should().BeEquivalentTo([_asignado.Id, extranjero.Id]);
    }

    [Fact]
    public async Task SePideA_de_Empresa_lo_aplica_la_lectura_X2_y_la_Query_no_lo_vuelve_a_filtrar()
    {
        // La base ya quitó el nivel si no se pide al país de la Empresa contratista del contrato (B-15b; sin país, se pide
        // todo): lo que llega, se pide. La Empresa propia no guarda país y la Query no lo deduce.
        _requisitos.Add(Requisito("Seguro de responsabilidad civil", entidad: "Empresa", sePideA: "Extranjeros"));

        (await Leer()).Should().ContainSingle().Which.Sujeto.Should().Be(SujetoRequerimientoTec.Empresa);
    }

    [Fact]
    public async Task Un_No_aplica_de_un_Trabajador_quita_el_nivel_solo_a_ese_Trabajador()
    {
        var otro = Trabajador.DeEmpresa(_propia.Id, "Marta", "Ruiz", "11111111H");
        _trabajadores.ListaTrabajadores.Add(otro);
        _requisitos.Add(Requisito("Formación en altura") with { NoAplicaSujetoIds = [_asignado.Id] });
        _requisitos.Add(Requisito("Seguro de responsabilidad civil", entidad: "Empresa") with { NoAplicaSujetoIds = [_propia.Id] });
        Asignar(trabajadores: [_asignado, otro]);

        var filas = await Leer();

        filas.Where(f => f.Sujeto == SujetoRequerimientoTec.Trabajador).Select(f => f.SujetoId).Should().Equal(otro.Id);
        filas.Should().ContainSingle(f => f.Sujeto == SujetoRequerimientoTec.Empresa,
            "en la Empresa contratista solo cuenta el «No aplica» para todos, que la base ya quitó (como la aptitud del Tenant TCE)");
    }

    [Fact]
    public async Task La_mascara_de_contratacion_no_filtra_los_requisitos_de_Empresa()
    {
        // La máscara solo acota requisitos de Trabajador: aunque la de un requisito de Empresa no incluya ningún tipo, la
        // Empresa propia lo sigue recibiendo.
        _requisitos.Add(Requisito("Seguro de responsabilidad civil", entidad: "Empresa", contrataciones: TiposContratacion.Ninguno));
        Asignar(trabajadores: [_asignado]);

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.Sujeto.Should().Be(SujetoRequerimientoTec.Empresa);
    }

    [Fact]
    public async Task Un_Trabajador_asignado_a_otro_contrato_no_aparece_en_este()
    {
        var otroContrato = Guid.NewGuid();
        _requisitos.AddRange([Requisito("Formación en altura"), Requisito("Formación en altura", contrato: otroContrato)]);
        Asignar(trabajadores: [_asignado]);
        Asignar(contrato: otroContrato, trabajadores: [_noAsignado]);

        var filas = await Leer();

        filas.Should().HaveCount(2);
        filas.Single(f => f.ContratoAccesoId == _contrato).SujetoId.Should().Be(_asignado.Id);
        filas.Single(f => f.ContratoAccesoId == otroContrato).SujetoId.Should().Be(_noAsignado.Id);
    }

    [Fact]
    public async Task Un_contrato_sin_asignaciones_de_este_Tenant_TEC_no_pide_nada_a_ningun_Trabajador()
    {
        // Lo que vería otro Tenant TEC: requisitos de un contrato al que este Tenant no ha asignado a nadie. En la base, además,
        // la función solo devuelve los contratos con una participación vigente del Tenant del contexto firmado.
        _requisitos.Add(Requisito("Formación en altura", contrato: Guid.NewGuid()));
        Asignar(trabajadores: [_asignado]);

        (await Leer()).Should().BeEmpty();
    }

    [Fact]
    public async Task Una_asignacion_a_un_contrato_que_X2_no_devuelve_no_da_filas()
    {
        // Sin participación vigente (o cerrado, o sin la línea Inbound del Tenant TCE) X-2 no devuelve el contrato: la
        // asignación que siga sin retirar no abre nada.
        _requisitos.Add(Requisito("Formación en altura"));
        Asignar(contrato: Guid.NewGuid(), trabajadores: [_asignado]);

        (await Leer()).Should().BeEmpty();
    }

    [Fact]
    public async Task Una_asignacion_al_Centro_que_el_contrato_ya_no_tiene_no_asigna()
    {
        // C4: la asignación vale para el contrato y su Centro de hoy, el que devuelve X-2.
        _requisitos.Add(Requisito("Formación en altura"));
        Asignar(centro: Guid.NewGuid(), trabajadores: [_asignado]);
        Asignar(trabajadores: [_noAsignado]);

        (await Leer()).Should().ContainSingle().Which.SujetoId.Should().Be(_noAsignado.Id);
    }

    [Fact]
    public async Task Sin_consentimiento_unico_el_Tenant_TEC_sigue_viendo_lo_que_se_le_pide()
    {
        // D10 y B9-3: el consentimiento (C1), la revocación (C2) y la confirmación del par (C3) deciden si el Tenant TCE lee lo
        // que se sube, no qué se pide al Tenant TEC. El falso no tiene ningún consentimiento, revocación ni confirmación.
        _requisitos.Add(Requisito("Formación en altura"));
        Asignar(trabajadores: [_asignado]);

        _asignaciones.ConsentimientosLecturaDocumental.Should().BeEmpty();
        (await Leer()).Should().ContainSingle().Which.SujetoId.Should().Be(_asignado.Id);
    }

    [Fact]
    public async Task Sin_requisitos_de_X2_no_hay_filas_aunque_haya_asignaciones()
    {
        Asignar(trabajadores: [_asignado]);

        (await Leer()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar, true)]
    [InlineData(EstadoAsignacionTrabajadorContrato.Confirmada, true)]
    [InlineData(EstadoAsignacionTrabajadorContrato.Rechazada, false)]
    public async Task Solo_una_asignacion_pendiente_o_confirmada_da_requerimientos_al_Tenant_TEC(
        EstadoAsignacionTrabajadorContrato estado, bool visible)
    {
        _requisitos.Add(Requisito("Formación en altura"));
        Asignar(trabajadores: [_asignado]);
        var asignacion = _asignaciones.Asignaciones.Single();
        typeof(AsignacionTrabajadorContratoAcceso).GetProperty(nameof(AsignacionTrabajadorContratoAcceso.Estado))!
            .SetValue(asignacion, estado);

        var filas = (await Leer()).Where(f => f.SujetoId == _asignado.Id).ToList();
        filas.Any().Should().Be(visible);
        filas.Should().NotContain(f => f.AsignacionSinConfirmar != (estado == EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar));
    }

    [Fact]
    public async Task El_mismo_contrato_y_Centro_no_bastan_si_el_Tenant_TCE_de_la_asignacion_no_coincide()
    {
        _requisitos.Add(Requisito("Formación en altura"));
        Asignar(trabajadores: [_asignado]);
        _asignaciones.Asignaciones.Add(AsignacionTrabajadorContratoAcceso.Asignar(
            Guid.NewGuid(), _contrato, _centro, _noAsignado.Id, Guid.NewGuid(), DateTime.UtcNow));

        (await Leer()).Should().ContainSingle().Which.SujetoId.Should().Be(_asignado.Id);
    }

    [Fact]
    public async Task Una_asignacion_retirada_no_asigna_a_nadie()
    {
        _requisitos.Add(Requisito("Formación en altura"));
        Asignar(retirada: true, trabajadores: [_asignado]);

        (await Leer()).Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_ParticipanteTec_no_hay_nada_y_no_se_llama_a_X2()
    {
        _requisitos.Add(Requisito("Formación en altura"));
        Asignar(trabajadores: [_asignado]);
        var lector = new LectorRequerimientosTecFalso(_requisitos, _tenantTce);

        (await Leer(Handler(lector, puerta: new PuertaQueNiega()))).Should().BeEmpty();
        var consulta = new ObtenerRequerimientosTecQuery(AvisarSinPermiso: true);
        await Assert.ThrowsAsync<AccesoListadoDenegadoException>(() => Handler(lector, puerta: new PuertaQueNiega())
            .Handle(consulta, default));
        lector.Llamadas.Should().Be(0);
        (await Handler(lector).Handle(consulta, default)).Should().ContainSingle().Which.SujetoId.Should().Be(_asignado.Id);
    }

    [Theory]
    [InlineData("GestorCae")]
    [InlineData("Consulta")]
    [InlineData(null)]
    public async Task Otro_rol_no_lee_nada(string? rol)
    {
        _requisitos.Add(Requisito("Formación en altura"));
        Asignar(trabajadores: [_asignado]);
        var lector = new LectorRequerimientosTecFalso(_requisitos, _tenantTce);

        (await Leer(Handler(lector, rol: rol))).Should().BeEmpty();
        await Assert.ThrowsAsync<AccesoListadoDenegadoException>(() => Handler(lector, rol: rol)
            .Handle(new ObtenerRequerimientosTecQuery(AvisarSinPermiso: true), default));
        lector.Llamadas.Should().Be(0);
    }

    [Fact]
    public async Task Un_Trabajador_eliminado_no_aparece()
    {
        _requisitos.Add(Requisito("Formación en altura"));
        Asignar(trabajadores: [_asignado, _noAsignado]);
        _asignado.MarcarComoEliminado(Guid.NewGuid());

        (await Leer()).Select(f => f.SujetoId).Should().Equal(_noAsignado.Id);
    }

    [Fact]
    public async Task Un_Trabajador_anonimizado_no_aparece()
    {
        _requisitos.Add(Requisito("Formación en altura"));
        Asignar(trabajadores: [_asignado, _noAsignado]);
        _asignado.Anonimizar(DateTime.UtcNow);

        (await Leer()).Select(f => f.SujetoId).Should().Equal(_noAsignado.Id);
    }

    [Fact]
    public async Task Cada_requisito_cuenta_solo_el_documento_de_su_tipo()
    {
        var alta = new TipoDocumento("Alta en la Seguridad Social", null, false, 3, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        _tipos.ListaTiposDocumento.Add(alta);
        _requisitos.AddRange([Requisito("Formación en altura"), Requisito("Alta en la Seguridad Social")]);
        Asignar(trabajadores: [_asignado]);
        DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);

        var filas = await Leer();

        filas.Should().HaveCount(2);
        filas.Single(f => f.TipoDocumentoNombre == "Formación en altura").Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeValidar);
        var sinDocumento = filas.Single(f => f.TipoDocumentoNombre == "Alta en la Seguridad Social");
        sinDocumento.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeSubir,
            "D1: el documento de otro tipo del mismo Trabajador no cubre este requisito");
        sinDocumento.DocumentosVigentes.Should().Be(0);
    }

    [Fact]
    public async Task Un_documento_vencido_eliminado_o_sustituido_no_cuenta_como_vigente()
    {
        _requisitos.Add(Requisito("Formación en altura"));
        Asignar(trabajadores: [_asignado]);
        DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddDays(-1)));
        DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca).MarcarComoEliminado(Guid.NewGuid());
        var antiguo = DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);
        var nuevo = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddDays(-30), VigenciaDocumento.VenceEl(_hoy.AddDays(-2)), "clave-original");
        antiguo.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeSubir);
        fila.DocumentosVigentes.Should().Be(0);
    }

    [Fact]
    public async Task El_plan_no_atribuye_el_bloqueo_a_varios_originales_si_el_tipo_es_ambiguo()
    {
        await PrepararFila(true);
        var duplicado = new TipoDocumento(_formacion.Nombre, null, false, 3, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        _tipos.ListaTiposDocumento.Add(duplicado);
        DocumentoDe(_asignado, duplicado, VigenciaDocumento.NoCaduca);
        var filas = await Handler().Handle(new() { ContratoDelPlanId = _contrato }, default);
        filas.Single().DocumentosVigentes.Should().Be(2);
        var tarea = ObtenerPlanDocumentalTecQueryHandler.Componer(_contrato, filas, Panorama())!.Sujetos.Single().Requerimientos.Single();
        tarea.AdmiteSubida.Should().BeFalse();
        tarea.MotivoBloqueoSubida.Should().BeNull();
    }

    [Theory]
    [InlineData("Formación en altura", true)]
    [InlineData("FORMACIÓN en altura", true)]
    [InlineData(" formación en altura ", true)]
    [InlineData("Formacion en altura", false)]
    [InlineData("Formación  en altura", false)]
    public async Task El_documento_se_empareja_por_el_nombre_del_catalogo_sin_distinguir_mayusculas(string pedido, bool corresponde)
    {
        _requisitos.Add(Requisito(pedido));
        Asignar(trabajadores: [_asignado]);
        DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);

        var fila = (await Leer()).Should().ContainSingle().Subject;

        (fila.Estado != EstadoRequerimientoTecSinVeredicto.PendienteDeSubir).Should().Be(corresponde);
        fila.AdmiteSubida.Should().Be(corresponde);
        fila.TipoDocumentoNombre.Should().Be(pedido, "D1: se enseña el nombre del catálogo del Tenant TCE");
    }

    [Fact]
    public async Task Cuenta_el_documento_de_cualquiera_de_los_tipos_propios_que_corresponden()
    {
        var otro = new TipoDocumento("FORMACIÓN EN ALTURA", null, false, 3, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        _tipos.ListaTiposDocumento.Add(otro);
        _requisitos.Add(Requisito("Formación en altura"));
        Asignar(trabajadores: [_asignado]);
        DocumentoDe(_asignado, otro, VigenciaDocumento.NoCaduca);

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.Estado.Should().NotBe(EstadoRequerimientoTecSinVeredicto.PendienteDeSubir);
        fila.DocumentosVigentes.Should().Be(1);
        fila.AdmiteSubida.Should().BeTrue("se sube con el tipo de nombre idéntico");
    }

    [Theory]
    [InlineData("CERTIFICADO DE APTITUD MÉDICA", TipoDocumento.NombreCertificadoAptitud, ProblemaTipoPropioTec.NombrePedidoNoValido)]
    [InlineData(TipoDocumento.NombreCertificadoAptitud, "certificado de aptitud médica", ProblemaTipoPropioTec.NoUtilizable)]
    [InlineData("certificado de aptitud médica", "certificado de aptitud médica", ProblemaTipoPropioTec.NombrePedidoNoValido)]
    public async Task El_certificado_de_aptitud_solo_se_empareja_por_su_nombre_exacto(string pedido, string propio, ProblemaTipoPropioTec problema)
    {
        var tipo = new TipoDocumento(propio, null, false, 3, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        _tipos.ListaTiposDocumento.Add(tipo);
        _requisitos.Add(Requisito(pedido));
        Asignar(trabajadores: [_asignado]);
        DocumentoDe(_asignado, tipo, VigenciaDocumento.NoCaduca);

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeSubir);
        fila.DocumentosVigentes.Should().Be(0);
        (fila.AdmiteSubida, fila.ProblemaTipoPropio).Should().Be((false, problema), "se dice en qué catálogo se arregla");
    }

    [Theory]
    [InlineData("falta", ProblemaTipoPropioTec.Falta)]
    [InlineData("archivado", ProblemaTipoPropioTec.NoUtilizable)]
    [InlineData("otro ambito", ProblemaTipoPropioTec.NoUtilizable)]
    [InlineData("de salud", ProblemaTipoPropioTec.DeSalud)]
    [InlineData("utilizable", null)]
    public async Task La_fila_dice_que_le_pasa_al_tipo_propio_que_hace_falta_para_subir(string caso, ProblemaTipoPropioTec? esperado)
    {
        const string nombre = "Manejo de plataformas";
        if (caso != "falta")
        {
            var tipo = new TipoDocumento(nombre, null, false, 3,
                caso == "otro ambito" ? AmbitoAplicacion.Empresa : AmbitoAplicacion.Trabajador,
                sensibilidad: caso == "de salud" ? SensibilidadDocumental.CategoriaEspecialSalud : SensibilidadDocumental.DatosPersonales);
            if (caso == "archivado")
                tipo.Archivar(null);
            _tipos.ListaTiposDocumento.Add(tipo);
        }
        _requisitos.Add(Requisito(nombre));
        Asignar(trabajadores: [_asignado]);

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.ProblemaTipoPropio.Should().Be(esperado);
        fila.AdmiteSubida.Should().Be(esperado is null);
    }

    [Theory]
    [InlineData("Manejo de plataformas", SujetoRequerimientoTec.Trabajador, ProblemaTipoPropioTec.Falta)]
    [InlineData("Informe médico", SujetoRequerimientoTec.Trabajador, ProblemaTipoPropioTec.FaltaSinRemedioPropio)]
    [InlineData("Seguro de responsabilidad civil", SujetoRequerimientoTec.Empresa, ProblemaTipoPropioTec.FaltaSinRemedioPropio)]
    public void Si_falta_el_tipo_solo_se_dice_que_se_puede_crear_cuando_serviria_para_subir(
        string nombre, SujetoRequerimientoTec sujeto, ProblemaTipoPropioTec esperado)
    {
        CriterioSubidaRequerimientoTec.ProblemaDelTipo([], nombre, sujeto).Should().Be(esperado);

        var mensaje = CriterioSubidaRequerimientoTec.ResolverTipoPropio([], nombre, sujeto).Error.Mensaje;
        mensaje.Should().NotContain("Soporte TALVEG").And.Contain(esperado == ProblemaTipoPropioTec.Falta
            ? "Un Administrador puede crearlo en Tipos de documento, con ese mismo nombre y para Trabajador."
            : "crearlo a mano no serviría para subirlo");
    }

    [Fact]
    public async Task Un_requisito_especifico_tambien_necesita_un_tipo_propio()
    {
        _requisitos.Add(Requisito("Plan de emergencia del Centro", ambito: "EspecificoCentro"));
        Asignar(trabajadores: [_asignado]);

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.AdmiteSubida.Should().BeFalse();
        fila.ProblemaTipoPropio.Should().Be(ProblemaTipoPropioTec.Falta);
    }

    [Fact]
    public async Task Un_requisito_de_documento_especifico_no_lo_cubre_un_documento_propio_general()
    {
        _requisitos.AddRange([Requisito("Formación en altura", ambito: "EspecificoTce"), Requisito("Formación en altura", ambito: "EspecificoCentro")]);
        Asignar(trabajadores: [_asignado]);
        DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);

        (await Leer()).Should().HaveCount(2).And.OnlyContain(f =>
            f.Estado == EstadoRequerimientoTecSinVeredicto.PendienteDeSubir && f.AdmiteSubida && f.DestinoPropuesto != null);
    }

    [Fact]
    public async Task Un_documento_de_salud_que_el_Tenant_TCE_no_podria_leer_no_cuenta()
    {
        var salud = new TipoDocumento("Reconocimiento médico completo", null, false, 3, AmbitoAplicacion.Trabajador);
        _tipos.ListaTiposDocumento.Add(salud);
        _requisitos.Add(Requisito("Reconocimiento médico completo"));
        Asignar(trabajadores: [_asignado]);
        DocumentoDe(_asignado, salud, VigenciaDocumento.NoCaduca);

        var fila = (await Leer()).Should().ContainSingle().Subject;
        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeSubir);
        fila.AdmiteSubida.Should().BeFalse();
    }

    [Fact]
    public async Task La_Empresa_propia_es_sujeto_en_cada_contrato_de_X2_aunque_no_tenga_ningun_Trabajador_asignado()
    {
        // CA-22 y C4: los documentos generales de la Empresa van siempre; ya no hay «IncluyeDocumentosEmpresa» (M1).
        var sinAsignaciones = Guid.NewGuid();
        _requisitos.AddRange([Requisito("Seguro de responsabilidad civil", "Empresa"), Requisito("Seguro de responsabilidad civil", "Empresa", sinAsignaciones)]);
        Asignar(trabajadores: [_asignado]);
        _documentos.ListaDocumentos.Add(Documento.DeEmpresa(_propia.Id, _seguro.Id, _hoy.AddMonths(-1), VigenciaDocumento.VenceEl(_hoy.AddDays(5)), "clave-original"));

        var filas = await Leer();

        filas.Select(f => f.ContratoAccesoId).Should().BeEquivalentTo([_contrato, sinAsignaciones]);
        var fila = filas.Single(f => f.ContratoAccesoId == sinAsignaciones);
        fila.Sujeto.Should().Be(SujetoRequerimientoTec.Empresa);
        fila.SujetoId.Should().Be(_propia.Id);
        fila.EmpresaSinEleccion.Should().BeTrue();
        fila.SujetoNombre.Should().Be("Montajes Moncayo S.L.");
        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeValidar);
        fila.EstadoDocumento.Should().Be(EstadoDocumento.Urgente);
    }

    [Fact]
    public async Task Con_dos_Empresas_propias_solo_se_prepara_la_elegida_mientras_siga_vigente()
    {
        var hermana = new Empresa("Montajes Moncayo Norte S.L.");
        _empresas.ListaEmpresas.Add(hermana);
        _requisitos.Add(Requisito("Seguro de responsabilidad civil", "Empresa"));
        var permiso = ConsentimientoLecturaDocumental.Otorgar(Guid.NewGuid(), "v1", DateTime.UtcNow, hermana.Id);
        _asignaciones.Consentimientos.Add(permiso);
        var fila = (await Leer()).Should().ContainSingle().Which;
        fila.SujetoId.Should().Be(hermana.Id);
        fila.EmpresaSinEleccion.Should().BeFalse();
        permiso.Revocar(Guid.NewGuid(), DateTime.UtcNow);
        (await Leer()).Should().BeEmpty();
    }

    [Fact]
    public async Task Con_dos_Empresas_propias_la_Empresa_no_es_sujeto()
    {
        _empresas.ListaEmpresas.Add(new Empresa("Montajes Moncayo Norte S.L."));
        _requisitos.Add(Requisito("Seguro de responsabilidad civil", "Empresa"));

        (await Leer()).Should().BeEmpty();
    }

    [Fact]
    public async Task Un_requisito_de_vehiculo_no_tiene_sujeto_asignado_y_no_sale()
    {
        _requisitos.Add(Requisito("ITV", "VehiculoOMaquina"));
        Asignar(trabajadores: [_asignado]);

        (await Leer()).Should().BeEmpty();
    }

    [Fact]
    public async Task El_Id_es_un_UUID_v5_estable_de_la_clave_por_tipo_y_distinto_por_sujeto()
    {
        var requisito = Requisito("Formación en altura");
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado, _noAsignado]);

        var primera = await Leer();
        var segunda = await Leer();

        primera.Select(f => f.Id).Should().Equal(segunda.Select(f => f.Id));
        primera.Select(f => f.Id).Should().OnlyHaveUniqueItems();
        var id = primera.Single(f => f.SujetoId == _asignado.Id).Id;
        id.Should().Be(IdRequerimientoTec.De(_contrato, requisito.TipoDocumentoId, SujetoRequerimientoTec.Trabajador, _asignado.Id));
        id.ToString("D")[14].Should().Be('5', "versión 5");
        "89ab".Should().Contain(id.ToString("D")[19].ToString(), "variante RFC");
    }

    [Fact]
    public void El_Id_v5_coincide_con_el_vector_de_la_RFC()
    {
        // RFC 9562, apéndice A.4: UUIDv5 de "www.example.com" en el espacio DNS. Fija el orden de bytes y los bits.
        IdRequerimientoTec.V5(Guid.Parse("6ba7b810-9dad-11d1-80b4-00c04fd430c8"), "www.example.com")
            .Should().Be(Guid.Parse("2ed6657d-e927-568b-95e1-2665a8aea6a2"));
    }
}
