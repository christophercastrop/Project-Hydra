using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.AnadirParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.AnularParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RetirarParticipacionContratoAcceso;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.RelacionesEmpresariales;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public class GestionarParticipacionesContratoAccesoTests
{
    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly Empresa _clienteEmpresarial = Empresa.CrearComoContraparte("Cliente empresarial del contrato", "B10380236");
    private readonly Empresa _segundaContratista = Empresa.CrearComoContraparte("Segunda Empresa contratista", "B10380228");
    private readonly ContratoAccesoRepositorioFalso _repositorio = new();
    private readonly ContratosAccesoQueryContextFalso _consultas = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly UnitOfWorkFalso _unidadDeTrabajo = new();
    private readonly AlcanceDatosServiceFalso _cartera;
    private readonly TimeProvider _reloj;
    private readonly ContratoAcceso _contrato;

    public GestionarParticipacionesContratoAccesoTests()
    {
        _reloj = new RelojFijo(new DateTimeOffset(_hoy.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Utc)));
        _contrato = TenantDeEntidad.Fijar(
            ContratoAcceso.Crear(_clienteEmpresarial.Id, Guid.NewGuid(), Guid.NewGuid(), _hoy.AddDays(-10), _hoy.AddDays(10), null), _tenant);
        _cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_contrato.ClienteEmpresarialId],
            centroIdsVisibles: [_contrato.CentroId]);
        _repositorio.Agregar(_contrato);
        _consultas.ListaContratos.Add(_contrato);
        _empresas.ListaEmpresas.Add(TenantDeEntidad.Fijar(_segundaContratista, _tenant));
    }

    private Task<Result<Guid>> AnadirAsync(DateOnly fechaAlta, IAlcanceDatosService? alcance = null,
        Guid? tenant = null, Guid? version = null, Guid? empresaContratistaId = null,
        TratamientoRequisitosReingreso? tratamiento = null, IAutorizacionInbound? permiso = null) =>
        new AnadirParticipacionContratoAccesoCommandHandler(
            _repositorio, _empresas, _consultas, alcance ?? _cartera, new CurrentUserServiceFalso(_usuario),
            new TenantActualFijo(tenant ?? _tenant), _unidadDeTrabajo, permiso ?? new AutorizacionInboundQuePermite(), _reloj)
        .Handle(new(_contrato.Id, empresaContratistaId ?? _segundaContratista.Id, fechaAlta, version ?? _contrato.Version, tratamiento),
            CancellationToken.None);

    private Task<Result> RetirarAsync(Guid participacionId, DateOnly fechaRetirada, IAlcanceDatosService? alcance = null,
        Guid? tenant = null, Guid? version = null) =>
        new RetirarParticipacionContratoAccesoCommandHandler(
            _repositorio, alcance ?? _cartera, _unidadDeTrabajo, new CurrentUserServiceFalso(_usuario),
            new TenantActualFijo(tenant ?? _tenant), _reloj, new AutorizacionInboundQuePermite(),
            new TransaccionDeComandoFalsa(), new InvalidadorAlcanceInerte(), _consultas)
        .Handle(new(_contrato.Id, participacionId, fechaRetirada, version ?? _contrato.Version), CancellationToken.None);

    private Task<Result> AnularAsync(Guid participacionId, IAlcanceDatosService? alcance = null, Guid? tenant = null, Guid? version = null) =>
        new AnularParticipacionContratoAccesoCommandHandler(
            _repositorio, alcance ?? _cartera, _unidadDeTrabajo, new CurrentUserServiceFalso(_usuario),
            new TenantActualFijo(tenant ?? _tenant), _reloj, new AutorizacionInboundQuePermite(),
            new TransaccionDeComandoFalsa(), new InvalidadorAlcanceInerte(), _consultas)
        .Handle(new(_contrato.Id, participacionId, version ?? _contrato.Version), CancellationToken.None);

    [Fact]
    public async Task Anadir_una_Empresa_contratista_elegible_guarda_y_devuelve_la_nueva_participacion()
    {
        var version = _contrato.Version;
        var resultado = await AnadirAsync(_hoy);

        resultado.EsExitoso.Should().BeTrue();
        var nueva = _contrato.Participaciones.Should().ContainSingle(p => p.EmpresaContratistaId == _segundaContratista.Id).Which;
        nueva.Id.Should().Be(resultado.Valor);
        nueva.Estado.Should().Be(EstadoParticipacionContrato.Activa);
        nueva.FechaAlta.Should().Be(_hoy);
        _contrato.Version.Should().NotBe(version);
        _unidadDeTrabajo.VecesGuardado.Should().Be(1);
    }

    /// <summary>
    /// R2-01: un Cliente empresarial o una Subcontrata de Outbound sin ninguna Relación Empresarial no es contraparte libre. Con
    /// la cartera acotada se rechaza; con el Tenant entero (control) se acepta, así que el rechazo viene del alcance.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Anadir_un_Cliente_empresarial_o_una_Subcontrata_sin_relaciones_solo_se_acepta_si_estan_en_su_alcance(
        bool cliente, bool tenantEntero)
    {
        var outbound = TenantDeEntidad.Fijar(cliente
            ? Empresa.CrearComoCliente("Kappa Cliente Nuevo S.A.", "B10380285", esCritico: false, notas: null, ejecutivoUsuarioId: null)
            : Empresa.CrearComoSubcontrata("Lambda Subcontrata Suelta S.L.", "B10380293", "Gestionada"), _tenant);
        _empresas.ListaEmpresas.Add(outbound);

        var resultado = await AnadirAsync(_hoy, tenantEntero ? new AlcanceDatosServiceFalso() : _cartera, empresaContratistaId: outbound.Id);

        if (tenantEntero)
        {
            resultado.EsExitoso.Should().BeTrue();
            _contrato.Participaciones.Should().Contain(p => p.EmpresaContratistaId == outbound.Id);
        }
        else
        {
            resultado.Error.Should().Be(ContratoAccesoErrores.NoEncontrado);
            _contrato.Participaciones.Should().NotContain(p => p.EmpresaContratistaId == outbound.Id);
            _unidadDeTrabajo.VecesGuardado.Should().Be(0);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Anadir_rechaza_una_Empresa_contratista_fuera_de_la_cartera_o_de_otro_Tenant(bool deOtroTenant)
    {
        if (deOtroTenant)
            TenantDeEntidad.Fijar(_segundaContratista, Guid.NewGuid());
        else
            _empresas.ListaRelacionesEmpresariales.Add(
                RelacionEmpresarial.Crear(_segundaContratista.Id, Guid.NewGuid(), _reloj.GetUtcNow().UtcDateTime));

        var resultado = await AnadirAsync(_hoy);

        resultado.Error.Should().Be(ContratoAccesoErrores.NoEncontrado);
        _contrato.Participaciones.Should().ContainSingle();
        _unidadDeTrabajo.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Anadir_rechaza_al_Cliente_empresarial_del_contrato_como_Empresa_contratista()
    {
        // La Empresa satisface el filtro de elegibilidad del falso, así que sin la guarda llegaría al dominio.
        _empresas.ListaEmpresas.Add(TenantDeEntidad.Fijar(_clienteEmpresarial, _tenant));

        var resultado = await AnadirAsync(_hoy, empresaContratistaId: _clienteEmpresarial.Id);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.CentroNoEncontrado");
        _contrato.Participaciones.Should().ContainSingle();
        _unidadDeTrabajo.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Retirar_hoy_conserva_el_historial_y_corta_la_vigencia_ese_dia()
    {
        var participacion = _contrato.AnadirParticipacion(_segundaContratista.Id, _hoy.AddDays(-2));

        var resultado = await RetirarAsync(participacion.Id, _hoy);

        resultado.EsExitoso.Should().BeTrue();
        participacion.Estado.Should().Be(EstadoParticipacionContrato.Retirada);
        participacion.FechaRetirada.Should().Be(_hoy);
        participacion.RetiradaPorUsuarioId.Should().Be(_usuario);
        participacion.VigenteEn(_hoy.AddDays(-1)).Should().BeTrue();
        participacion.VigenteEn(_hoy).Should().BeFalse();
        _unidadDeTrabajo.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Rechaza_una_fecha_de_retirada_futura_si_la_participacion_ya_empezo()
    {
        var participacion = _contrato.AnadirParticipacion(_segundaContratista.Id, _hoy.AddDays(-1));

        var resultado = await RetirarAsync(participacion.Id, _hoy.AddDays(1));

        resultado.Error.Codigo.Should().Be("ContratoAcceso.FechaRetiradaInvalida");
        participacion.EstaActiva.Should().BeTrue();
        _unidadDeTrabajo.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Salir_antes_del_alta_anula_sin_consumir_dias_y_permite_otra_alta(bool medianteRetirada)
    {
        var participacion = _contrato.AnadirParticipacion(_segundaContratista.Id, _hoy.AddDays(2));

        var resultado = medianteRetirada ? await RetirarAsync(participacion.Id, _hoy) : await AnularAsync(participacion.Id);

        resultado.EsExitoso.Should().BeTrue();
        participacion.Estado.Should().Be(EstadoParticipacionContrato.Anulada);
        participacion.FechaRetirada.Should().BeNull();
        participacion.RetiradaPorUsuarioId.Should().Be(_usuario);
        participacion.VigenteEn(participacion.FechaAlta).Should().BeFalse();
        _unidadDeTrabajo.VecesGuardado.Should().Be(1);

        var reingreso = await AnadirAsync(_hoy.AddDays(1), tratamiento: TratamientoRequisitosReingreso.Conservar);
        reingreso.EsExitoso.Should().BeTrue();
        reingreso.Valor.Should().NotBe(participacion.Id);
        _contrato.Participaciones.Should().ContainSingle(p => p.Id == reingreso.Valor && p.EstaActiva);
        _unidadDeTrabajo.VecesGuardado.Should().Be(2);
    }

    [Fact]
    public async Task Retirar_la_ultima_participacion_activa_se_rechaza()
    {
        var participacion = _contrato.Participaciones.Single();

        var resultado = await RetirarAsync(participacion.Id, _hoy);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.TransicionNoPermitida");
        resultado.Error.Mensaje.Should().Contain("conserva al menos una Empresa contratista");
        participacion.EstaActiva.Should().BeTrue();
        _unidadDeTrabajo.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_el_Centro_de_baja_retira_o_anula_solo_quien_lo_veia_antes(bool anular)
    {
        var participacion = _contrato.AnadirParticipacion(_segundaContratista.Id, _hoy.AddDays(anular ? 1 : -1));
        AlcanceDatosServiceFalso Cartera(Guid clienteEmpresarial) => new(tieneAccesoTotal: false,
            clienteIdsVisibles: [clienteEmpresarial], centroIdsVisibles: []);
        Task<Result> Terminar(Guid clienteEmpresarial, Guid? tenant = null) => anular
            ? AnularAsync(participacion.Id, Cartera(clienteEmpresarial), tenant)
            : RetirarAsync(participacion.Id, _hoy, Cartera(clienteEmpresarial), tenant);

        (await Terminar(_contrato.ClienteEmpresarialId)).Error.Should().Be(ContratoAccesoErrores.NoEncontrado, "el Centro está vigente y no lo ve");
        _consultas.CentrosDeBaja.Add(_contrato.CentroId);
        (await Terminar(Guid.NewGuid())).Error.Should().Be(ContratoAccesoErrores.NoEncontrado, "es de otro Cliente empresarial");
        (await Terminar(_contrato.ClienteEmpresarialId, Guid.NewGuid())).Error.Should().Be(ContratoAccesoErrores.NoEncontrado, "es de otro Tenant");
        participacion.EstaActiva.Should().BeTrue();
        _unidadDeTrabajo.VecesGuardado.Should().Be(0);

        (await Terminar(_contrato.ClienteEmpresarialId)).EsExitoso.Should().BeTrue();

        participacion.Estado.Should().Be(anular ? EstadoParticipacionContrato.Anulada : EstadoParticipacionContrato.Retirada);
        _unidadDeTrabajo.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Anular_la_ultima_participacion_activa_se_rechaza()
    {
        var contratoFuturo = TenantDeEntidad.Fijar(
            ContratoAcceso.Crear(_contrato.ClienteEmpresarialId, _contrato.CentroId, _segundaContratista.Id, _hoy.AddDays(2), null, null),
            _tenant);
        _repositorio.Agregar(contratoFuturo);
        var participacion = contratoFuturo.Participaciones.Single();

        var resultado = await new AnularParticipacionContratoAccesoCommandHandler(
                _repositorio, _cartera, _unidadDeTrabajo, new CurrentUserServiceFalso(_usuario),
                new TenantActualFijo(_tenant), _reloj, new AutorizacionInboundQuePermite(),
                new TransaccionDeComandoFalsa(), new InvalidadorAlcanceInerte(), _consultas)
            .Handle(new(contratoFuturo.Id, participacion.Id, contratoFuturo.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.TransicionNoPermitida");
        participacion.EstaActiva.Should().BeTrue();
        _unidadDeTrabajo.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(TratamientoRequisitosReingreso.Conservar)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar)]
    [InlineData(TratamientoRequisitosReingreso.Limpiar)]
    public async Task Reincorporar_registra_la_eleccion_solo_en_la_nueva_Participacion(TratamientoRequisitosReingreso tratamiento)
    {
        var anterior = _contrato.AnadirParticipacion(_segundaContratista.Id, _hoy.AddDays(-3));
        _contrato.RetirarParticipacionPorId(anterior.Id, _hoy.AddDays(-1), _usuario, _reloj.GetUtcNow().UtcDateTime);
        var version = _contrato.Version;

        var resultado = await AnadirAsync(_hoy, tratamiento: tratamiento);

        resultado.EsExitoso.Should().BeTrue();
        var nueva = _contrato.Participaciones.Single(p => p.Id == resultado.Valor);
        nueva.TratamientoReingreso.Should().Be(tratamiento);
        nueva.ReingresoEnUtc.Should().Be(_reloj.GetUtcNow().UtcDateTime);
        nueva.ReingresoPorUsuarioId.Should().Be(_usuario);
        anterior.TratamientoReingreso.Should().BeNull();
        anterior.Estado.Should().Be(EstadoParticipacionContrato.Retirada);
        _contrato.Version.Should().NotBe(version);
        _unidadDeTrabajo.VecesGuardado.Should().Be(1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData((TratamientoRequisitosReingreso)99)]
    public async Task No_presupone_conservar_si_falta_la_eleccion_o_no_puede_aplicarla(TratamientoRequisitosReingreso? tratamiento)
    {
        var anterior = _contrato.AnadirParticipacion(_segundaContratista.Id, _hoy.AddDays(-3));
        _contrato.RetirarParticipacionPorId(anterior.Id, _hoy.AddDays(-1), _usuario, _reloj.GetUtcNow().UtcDateTime);
        var version = _contrato.Version;

        var resultado = await AnadirAsync(_hoy, tratamiento: tratamiento);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.TransicionNoPermitida");
        _contrato.Participaciones.Should().HaveCount(2);
        anterior.Estado.Should().Be(EstadoParticipacionContrato.Retirada);
        _contrato.Version.Should().Be(version);
        _unidadDeTrabajo.VecesGuardado.Should().Be(0);
    }

    private sealed class SinGestionInbound : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(capacidad != CapacidadInbound.GestionarInbound);
    }

    [Theory]
    [InlineData("versión", TratamientoRequisitosReingreso.Conservar)]
    [InlineData("versión", TratamientoRequisitosReingreso.Rechazar)]
    [InlineData("versión", TratamientoRequisitosReingreso.Limpiar)]
    [InlineData("capacidad", TratamientoRequisitosReingreso.Conservar)]
    [InlineData("capacidad", TratamientoRequisitosReingreso.Rechazar)]
    [InlineData("capacidad", TratamientoRequisitosReingreso.Limpiar)]
    [InlineData("tenant", TratamientoRequisitosReingreso.Conservar)]
    [InlineData("tenant", TratamientoRequisitosReingreso.Rechazar)]
    [InlineData("tenant", TratamientoRequisitosReingreso.Limpiar)]
    [InlineData("cartera", TratamientoRequisitosReingreso.Conservar)]
    [InlineData("cartera", TratamientoRequisitosReingreso.Rechazar)]
    [InlineData("cartera", TratamientoRequisitosReingreso.Limpiar)]
    public async Task El_reingreso_respeta_las_guardas_del_alta(string impedimento, TratamientoRequisitosReingreso tratamiento)
    {
        var anterior = _contrato.AnadirParticipacion(_segundaContratista.Id, _hoy.AddDays(-3));
        var caducada = _contrato.Version;
        _contrato.RetirarParticipacionPorId(anterior.Id, _hoy.AddDays(-1), _usuario, _reloj.GetUtcNow().UtcDateTime);
        var version = _contrato.Version;
        var tenant = impedimento == "tenant" ? Guid.NewGuid() : _tenant;
        if (impedimento == "tenant")
            TenantDeEntidad.Fijar(_segundaContratista, tenant);

        var resultado = await AnadirAsync(_hoy,
            alcance: impedimento == "cartera" ? new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid()]) : _cartera,
            tenant: tenant, version: impedimento == "versión" ? caducada : version,
            tratamiento: tratamiento, permiso: impedimento == "capacidad" ? new SinGestionInbound() : null);

        resultado.Error.Codigo.Should().Be(impedimento switch
        {
            "versión" => ConcurrenciaOptimista.CodigoConflicto,
            "capacidad" => AutorizacionInboundErrores.SinCapacidad.Codigo,
            _ => ContratoAccesoErrores.NoEncontrado.Codigo
        });
        _contrato.Version.Should().Be(version);
        _contrato.Participaciones.Should().HaveCount(2);
        _unidadDeTrabajo.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Tras_retirar_rechaza_el_alta_el_mismo_dia_y_admite_el_dia_siguiente()
    {
        var diaRetirada = _hoy.AddDays(-1);
        var anterior = _contrato.AnadirParticipacion(_segundaContratista.Id, _hoy.AddDays(-3));
        _contrato.RetirarParticipacionPorId(anterior.Id, diaRetirada, _usuario, _reloj.GetUtcNow().UtcDateTime);

        var mismoDia = await AnadirAsync(diaRetirada, tratamiento: TratamientoRequisitosReingreso.Conservar);

        mismoDia.Error.Codigo.Should().Be("ContratoAcceso.FechaAltaInvalida");
        _unidadDeTrabajo.VecesGuardado.Should().Be(0);

        var diaSiguiente = await AnadirAsync(diaRetirada.AddDays(1), tratamiento: TratamientoRequisitosReingreso.Conservar);

        diaSiguiente.EsExitoso.Should().BeTrue();
        diaSiguiente.Valor.Should().NotBe(anterior.Id);
        anterior.Estado.Should().Be(EstadoParticipacionContrato.Retirada);
        _contrato.Participaciones.Should().ContainSingle(p => p.Id == diaSiguiente.Valor && p.FechaAlta == _hoy && p.EstaActiva);
        _unidadDeTrabajo.VecesGuardado.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_peticion_sobre_la_participacion_historica_no_cambia_el_reingreso(bool anulacion)
    {
        var anterior = _contrato.AnadirParticipacion(_segundaContratista.Id, _hoy.AddDays(-3));
        _contrato.RetirarParticipacionPorId(anterior.Id, _hoy.AddDays(-1), _usuario, _reloj.GetUtcNow().UtcDateTime);
        var posterior = _contrato.AnadirParticipacion(_segundaContratista.Id, anulacion ? _hoy.AddDays(1) : _hoy,
            TratamientoRequisitosReingreso.Conservar, _usuario, _reloj.GetUtcNow().UtcDateTime);

        var resultado = anulacion ? await AnularAsync(anterior.Id) : await RetirarAsync(anterior.Id, _hoy);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.TransicionNoPermitida");
        posterior.EstaActiva.Should().BeTrue();
        _unidadDeTrabajo.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData("alta", "cartera")]
    [InlineData("retirada", "cartera")]
    [InlineData("anulación", "cartera")]
    [InlineData("alta", "tenant")]
    [InlineData("retirada", "tenant")]
    [InlineData("anulación", "tenant")]
    [InlineData("alta", "versión")]
    [InlineData("retirada", "versión")]
    [InlineData("anulación", "versión")]
    [InlineData("alta", "sin versión")]
    [InlineData("retirada", "sin versión")]
    [InlineData("anulación", "sin versión")]
    [InlineData("alta", "cartera", true)]
    [InlineData("retirada", "cartera", true)]
    [InlineData("anulación", "cartera", true)]
    [InlineData("alta", "tenant", true)]
    [InlineData("retirada", "tenant", true)]
    [InlineData("anulación", "tenant", true)]
    public async Task Las_escrituras_comprueban_la_cartera_y_el_Tenant_antes_de_exigir_la_version_vista(
        string accion, string impedimento, bool sinVersion = false)
    {
        var segundaActiva = _contrato.AnadirParticipacion(Guid.NewGuid(), _hoy.AddDays(-2));
        var terceraFutura = _contrato.AnadirParticipacion(Guid.NewGuid(), _hoy.AddDays(2));
        var versionAnterior = _contrato.Version;
        var alcance = impedimento == "cartera" ? new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid()]) : _cartera;
        var tenant = impedimento == "tenant" ? Guid.NewGuid() : _tenant;
        var version = impedimento switch
        {
            "versión" => Guid.NewGuid(),
            "sin versión" => Guid.Empty,
            _ => sinVersion ? Guid.Empty : versionAnterior
        };
        // La Empresa contratista supera su propio filtro de Tenant si falta la guarda del contrato.
        if (accion == "alta" && impedimento == "tenant")
            TenantDeEntidad.Fijar(_segundaContratista, tenant);

        Result resultado = accion switch
        {
            "alta" => await AnadirAsync(_hoy, alcance, tenant, version),
            "retirada" => await RetirarAsync(segundaActiva.Id, _hoy, alcance, tenant, version),
            "anulación" => await AnularAsync(terceraFutura.Id, alcance, tenant, version),
            _ => throw new ArgumentOutOfRangeException(nameof(accion))
        };

        resultado.Error.Codigo.Should().Be(impedimento switch
        {
            "versión" => ConcurrenciaOptimista.CodigoConflicto,
            "sin versión" => "ContratoAcceso.VersionRequerida",
            _ => ContratoAccesoErrores.NoEncontrado.Codigo
        });
        _contrato.Participaciones.Should().HaveCount(3).And.OnlyContain(p => p.EstaActiva);
        _contrato.Version.Should().Be(versionAnterior);
        _unidadDeTrabajo.VecesGuardado.Should().Be(0);
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }
}
