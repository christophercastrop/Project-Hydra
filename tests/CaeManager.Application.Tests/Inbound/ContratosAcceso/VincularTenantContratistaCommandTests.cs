using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosReferenciaVinculo;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// El vínculo del contrato de acceso con el Tenant TEC (DN-1, decisión de Chris del 2026-12-05): por el CIF de su Empresa
/// contratista, resuelto en la base (<see cref="IVinculoContratoPorCif"/>, aquí un doble que anota si se le llamó), o copiado
/// de otro contrato del mismo Tenant TCE (atajo). Misma autoridad en los dos: capacidad, lado de gestión y cartera del
/// Cliente empresarial, con el mismo error fuera de cartera que para un contrato que no existe. Qué hace la función bajo
/// <c>cae_app_runtime</c> lo mide la integración (<c>VinculoContratoPorCifBajoRuntimeTests</c>), solo en CI.
/// </summary>
public class VincularTenantContratistaCommandTests
{
    private readonly Guid _clienteEmpresarial = Guid.NewGuid();
    private readonly Guid _empresaContratista = Guid.NewGuid();
    private readonly ContratoAccesoRepositorioFalso _repositorio = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly ContratoAcceso _contrato;

    public VincularTenantContratistaCommandTests()
    {
        _contrato = Contrato(_empresaContratista);
    }

    private ContratoAcceso Contrato(Guid empresaContratista, Guid? tenantTec = null)
    {
        var contrato = ContratoAcceso.Crear(_clienteEmpresarial, Guid.NewGuid(), empresaContratista, new DateOnly(2026, 3, 1), null, null);
        if (tenantTec is { } tenant)
            contrato.VincularTenantContratista(tenant);
        _repositorio.Agregar(contrato);
        return contrato;
    }

    private static AlcanceDatosServiceFalso FueraDeCartera() => new(tieneAccesoTotal: false, clienteIdsVisibles: []);

    private static AlcanceDatosServiceFalso Portal() => new(tieneAccesoTotal: false, clienteIdsVisibles: null, ladoDeGestion: false);

    private VincularTenantContratistaCommandHandler PorCif(
        VinculoFalso vinculo, AlcanceDatosServiceFalso? alcance = null, IAutorizacionInbound? autorizacion = null) =>
        new(_repositorio, alcance ?? new AlcanceDatosServiceFalso(), autorizacion ?? new AutorizacionInboundQuePermite(), vinculo);

    private VincularComoEnContratoCommandHandler Atajo(AlcanceDatosServiceFalso? alcance = null, IAutorizacionInbound? autorizacion = null) =>
        new(_repositorio, alcance ?? new AlcanceDatosServiceFalso(), _unitOfWork, autorizacion ?? new AutorizacionInboundQuePermite());

    [Theory]
    [InlineData(ResultadoVinculoPorCif.Vinculado, null)]
    [InlineData(ResultadoVinculoPorCif.SinCoincidencia, "ContratoAcceso.SinCoincidenciaCif")]
    [InlineData(ResultadoVinculoPorCif.YaVinculado, "ContratoAcceso.TenantContratistaYaVinculado")]
    [InlineData(ResultadoVinculoPorCif.ConflictoVersion, ConcurrenciaOptimista.CodigoConflicto)]
    [InlineData(ResultadoVinculoPorCif.LimiteSuperado, "CotejoCif.LimiteSuperado")]
    [InlineData(ResultadoVinculoPorCif.Denegado, "Inbound.SinCapacidad")]
    public async Task Traduce_la_respuesta_de_la_funcion_y_le_pasa_el_contrato_y_su_Version(ResultadoVinculoPorCif respuesta, string? error)
    {
        var vinculo = new VinculoFalso(respuesta);

        var resultado = await PorCif(vinculo).Handle(new VincularTenantContratistaCommand(_contrato.Id, _contrato.Version), CancellationToken.None);

        vinculo.Llamadas.Should().Equal((_contrato.Id, _contrato.Version));
        if (error is null)
            resultado.EsExitoso.Should().BeTrue();
        else
            resultado.Error.Codigo.Should().Be(error == "Inbound.SinCapacidad" ? AutorizacionInboundErrores.SinCapacidad.Codigo : error);
    }

    [Fact]
    public async Task Sin_capacidad_o_desde_el_portal_no_llama_a_la_funcion()
    {
        var vinculo = new VinculoFalso(ResultadoVinculoPorCif.Vinculado);

        var sinCapacidad = await PorCif(vinculo, autorizacion: new AutorizacionInboundSoloCon(CapacidadInbound.LeerInbound))
            .Handle(new VincularTenantContratistaCommand(_contrato.Id), CancellationToken.None);
        var portal = await PorCif(vinculo, Portal()).Handle(new VincularTenantContratistaCommand(_contrato.Id), CancellationToken.None);

        sinCapacidad.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        portal.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        vinculo.Llamadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Fuera_de_cartera_responde_como_si_el_contrato_no_existiera_y_no_llama_a_la_funcion()
    {
        var vinculo = new VinculoFalso(ResultadoVinculoPorCif.Vinculado);

        var fueraDeCartera = await PorCif(vinculo, FueraDeCartera()).Handle(new VincularTenantContratistaCommand(_contrato.Id), CancellationToken.None);
        var inexistente = await PorCif(vinculo).Handle(new VincularTenantContratistaCommand(Guid.NewGuid()), CancellationToken.None);

        fueraDeCartera.Error.Codigo.Should().Be("ContratoAcceso.NoEncontrado");
        fueraDeCartera.Error.Should().Be(inexistente.Error);
        vinculo.Llamadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Ya_vinculado_u_otra_Version_se_responden_sin_cotejar()
    {
        var vinculo = new VinculoFalso(ResultadoVinculoPorCif.Vinculado);
        var vinculado = Contrato(_empresaContratista, Guid.NewGuid());

        var yaVinculado = await PorCif(vinculo).Handle(new VincularTenantContratistaCommand(vinculado.Id), CancellationToken.None);
        var otraVersion = await PorCif(vinculo).Handle(new VincularTenantContratistaCommand(_contrato.Id, Guid.NewGuid()), CancellationToken.None);

        yaVinculado.Error.Codigo.Should().Be("ContratoAcceso.TenantContratistaYaVinculado");
        otraVersion.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        vinculo.Llamadas.Should().BeEmpty("ni cuentan para los límites del cotejo ni dejan traza");
    }

    [Fact]
    public async Task El_atajo_copia_el_Tenant_TEC_de_un_contrato_vinculado_con_la_misma_Empresa_contratista()
    {
        var tenantTec = Guid.NewGuid();
        var referencia = Contrato(_empresaContratista, tenantTec);

        var resultado = await Atajo().Handle(
            new VincularComoEnContratoCommand(_contrato.Id, referencia.Id, _contrato.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        _contrato.TenantContratistaId.Should().Be(tenantTec);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task El_atajo_rechaza_otra_Empresa_contratista_una_referencia_sin_vincular_y_la_del_propio_contrato()
    {
        var otraEmpresa = Contrato(Guid.NewGuid(), Guid.NewGuid());
        var sinVincular = Contrato(_empresaContratista);

        foreach (var referencia in new[] { otraEmpresa.Id, sinVincular.Id, _contrato.Id })
        {
            var resultado = await Atajo().Handle(new VincularComoEnContratoCommand(_contrato.Id, referencia), CancellationToken.None);
            resultado.Error.Should().Be(VincularComoEnContratoCommandHandler.ReferenciaNoValida);
        }
        _contrato.TenantContratistaId.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task El_atajo_trata_una_referencia_de_otro_Tenant_o_fuera_de_cartera_como_inexistente()
    {
        // Otro Tenant: la RLS no la deja ver y el repositorio no la devuelve.
        var deOtroTenant = ContratoAcceso.Crear(_clienteEmpresarial, Guid.NewGuid(), _empresaContratista, new DateOnly(2026, 3, 1), null, null);
        deOtroTenant.VincularTenantContratista(Guid.NewGuid());
        var otroCliente = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), _empresaContratista, new DateOnly(2026, 3, 1), null, null);
        otroCliente.VincularTenantContratista(Guid.NewGuid());
        _repositorio.Agregar(otroCliente);
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteEmpresarial]);

        var otroTenant = await Atajo(cartera).Handle(new VincularComoEnContratoCommand(_contrato.Id, deOtroTenant.Id), CancellationToken.None);
        var fueraDeCartera = await Atajo(cartera).Handle(new VincularComoEnContratoCommand(_contrato.Id, otroCliente.Id), CancellationToken.None);
        var contratoFuera = await Atajo(FueraDeCartera()).Handle(new VincularComoEnContratoCommand(_contrato.Id, otroCliente.Id), CancellationToken.None);

        otroTenant.Error.Should().Be(VinculoTenantContratistaErrores.NoEncontrado);
        fueraDeCartera.Error.Should().Be(VinculoTenantContratistaErrores.NoEncontrado);
        contratoFuera.Error.Should().Be(VinculoTenantContratistaErrores.NoEncontrado);
        _contrato.TenantContratistaId.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task El_atajo_sin_capacidad_desde_el_portal_o_con_otra_Version_no_escribe()
    {
        var referencia = Contrato(_empresaContratista, Guid.NewGuid());

        var sinCapacidad = await Atajo(autorizacion: new AutorizacionInboundSoloCon(CapacidadInbound.LeerInbound))
            .Handle(new VincularComoEnContratoCommand(_contrato.Id, referencia.Id), CancellationToken.None);
        var portal = await Atajo(Portal()).Handle(new VincularComoEnContratoCommand(_contrato.Id, referencia.Id), CancellationToken.None);
        var otraVersion = await Atajo().Handle(new VincularComoEnContratoCommand(_contrato.Id, referencia.Id, Guid.NewGuid()), CancellationToken.None);

        sinCapacidad.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        portal.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        otraVersion.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        _contrato.TenantContratistaId.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Las_referencias_del_atajo_son_los_contratos_vinculados_visibles_con_la_misma_Empresa_contratista()
    {
        var contexto = new ContratosAccesoQueryContextFalso();
        var valida = Contrato(_empresaContratista, Guid.NewGuid());
        Contrato(Guid.NewGuid(), Guid.NewGuid()); // vinculado, pero con otra Empresa contratista
        Contrato(_empresaContratista); // misma Empresa contratista, sin vincular
        contexto.ListaContratos.AddRange(_repositorio.Contratos);
        var handler = new ObtenerContratosReferenciaVinculoQueryHandler(contexto, new AlcanceDatosServiceFalso(), new AutorizacionInboundQuePermite());

        var referencias = await handler.Handle(new ObtenerContratosReferenciaVinculoQuery(_contrato.Id), CancellationToken.None);
        var deUnVinculado = await handler.Handle(new ObtenerContratosReferenciaVinculoQuery(valida.Id), CancellationToken.None);
        var fueraDeCartera = await new ObtenerContratosReferenciaVinculoQueryHandler(contexto, FueraDeCartera(), new AutorizacionInboundQuePermite())
            .Handle(new ObtenerContratosReferenciaVinculoQuery(_contrato.Id), CancellationToken.None);
        var portal = await new ObtenerContratosReferenciaVinculoQueryHandler(contexto, Portal(), new AutorizacionInboundQuePermite())
            .Handle(new ObtenerContratosReferenciaVinculoQuery(_contrato.Id), CancellationToken.None);

        referencias.Select(r => r.Id).Should().Equal(valida.Id);
        deUnVinculado.Should().BeEmpty();
        fueraDeCartera.Should().BeEmpty();
        portal.Should().BeEmpty();
    }

    private sealed class VinculoFalso(ResultadoVinculoPorCif respuesta) : IVinculoContratoPorCif
    {
        public List<(Guid, Guid)> Llamadas { get; } = [];

        public Task<ResultadoVinculoPorCif> VincularAsync(Guid contratoAccesoId, Guid version, CancellationToken cancellationToken = default)
        {
            Llamadas.Add((contratoAccesoId, version));
            return Task.FromResult(respuesta);
        }
    }

    private sealed class AutorizacionInboundSoloCon(CapacidadInbound concedida) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(capacidad == concedida);
    }
}
