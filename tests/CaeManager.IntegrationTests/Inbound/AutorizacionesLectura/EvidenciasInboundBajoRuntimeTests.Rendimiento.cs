using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.MultiTenancy;
using FluentAssertions;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class EvidenciasInboundBajoRuntimeTests
{
    private sealed class RetirarInforme(TenantActualAmbiental tenant) : IInvalidadorAlcance
    {
        public int Veces { get; private set; }
        public void Invalidar()
        {
            if (++Veces == 2)
                tenant.TenantId = null;
        }
    }

    private async Task<RendimientoTceDto> ActividadAsync()
    {
        await using var contexto = AbrirContexto();
        var consulta = new ObtenerRendimientoTceQueryHandler(new AutorizacionInboundQuePermite(),
            new AlcanceDatosServiceFalso(), new InvalidadorAlcanceInerte(), contexto, contexto, contexto, contexto, Usuario(),
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_usuarioLector)),
            new TenantActualAmbiental { TenantId = _lector.Id }, TimeProvider.System);
        return (await consulta.Handle(new(_hoy.AddDays(-1), DiaDeNegocio.Hoy()), default))!;
    }

    [Fact]
    public async Task RendimientoTce_exige_el_Tenant_entero_y_renueva_la_autorizacion_antes_de_entregar_cifras()
    {
        await using var contexto = AbrirContexto();
        var tenant = new TenantActualAmbiental { TenantId = _lector.Id };
        var retiro = new RetirarInforme(tenant);
        var reloj = new RelojDePrueba.RelojFijo(DateTimeOffset.UtcNow);
        var hoy = DiaDeNegocio.Hoy(reloj);
        var periodo = new ObtenerRendimientoTceQuery(hoy, hoy);
        ObtenerRendimientoTceQueryHandler Crear(AlcanceDatosServiceFalso alcance, ActorAuditoria? actor = null) =>
            new(new AutorizacionInboundQuePermite(), alcance, retiro, contexto, contexto, contexto, contexto, Usuario(),
                new ActorAuditoriaFijoFalso(actor ?? ActorAuditoria.Normal(_usuarioLector)), tenant,
                reloj);
        (await Crear(new()).Handle(new(hoy, hoy.AddDays(1)), default)).Should().BeNull();
        (await Crear(new()).Handle(new(hoy, hoy.AddDays(-1)), default)).Should().BeNull();
        (await Crear(new(), ActorAuditoria.SinResolver).Handle(periodo, default)).Should().BeNull();
        (await Crear(new(), ActorAuditoria.Normal(_relevoLector)).Handle(periodo, default)).Should().BeNull();
        (await Crear(new()).Handle(periodo, default)).Should().BeNull();
        retiro.Veces.Should().Be(2);

        var restringido = new ObtenerRendimientoTceQueryHandler(new AutorizacionInboundQuePermite(),
            Alcance(), new InvalidadorAlcanceInerte(), contexto, contexto, contexto, contexto, Usuario(),
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_usuarioLector)),
            new TenantActualAmbiental { TenantId = _lector.Id }, reloj);
        (await restringido.Handle(periodo, default)).Should().BeNull();
    }

    [Fact]
    public async Task RendimientoTce_conserva_el_total_pero_solo_promedia_originales_con_fecha_de_subida()
    {
        await using var contexto = AbrirContexto();
        var pendientes = new List<(VeredictoInbound Veredicto, int? Segundos)>();
        var huella = new string('a', 64);
        var originales = new Queue<Guid>(await CrearOriginalesLegiblesAsync(3));
        foreach (var segundos in new int?[] { null, 60, 180 })
        {
            var documento = originales.Dequeue();
            var objeto = new VeredictoInbound.Objeto(_contrato.Id, _contratista.Id, documento, huella,
                _tipoFormacionX, _hoy, null);
            var veredicto = VeredictoInbound.Validar(objeto, ViaVeredictoInbound.Manual, _usuarioLector, DateTime.UtcNow);
            contexto.VeredictosInbound.Add(veredicto);
            pendientes.Add((veredicto, segundos));
        }
        await contexto.SaveChangesAsync();
        await Task.Delay(VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1));
        foreach (var (veredicto, segundos) in pendientes)
        {
            var documento = veredicto.DocumentoOrigenId;
            var ahora = DateTime.UtcNow;
            var registrado = veredicto.RegistradoEnUtc;
            var evidencia = EvidenciaInbound.Registrar(new(_contrato.Id, _contratista.Id, documento, _autorizacion),
                _tipoFormacionX, new(_ana, "Ana Pérez", "12345678Z"), _hoy, null, false, null,
                new($"{_lector.Id:N}/{documento:N}.pdf", huella), _usuarioLector, ahora,
                segundos is int s ? registrado.AddSeconds(-s) : null, veredictoPrevio: veredicto);
            contexto.EvidenciasInbound.Add(evidencia);
            await contexto.SaveChangesAsync();
        }

        var informe = await ActividadAsync();
        informe.Manuales.Validadas.Should().Be(3);
        informe.OriginalesConTiempoMedible.Should().Be(2);
        informe.MediaSegundosDesdeSubidaHastaVeredicto.Should().Be(120);
    }

    [Fact]
    public async Task RendimientoTce_cuenta_los_dos_destinos_del_lote_solo_al_materializar()
    {
        var comando = await PrepararLoteAsync();
        await using var contexto = AbrirContexto();
        (await RegistroPrevio(contexto).Handle(comando, default)).EsExitoso.Should().BeTrue();
        var pendiente = await ActividadAsync();
        pendiente.PorLote.Total.Should().Be(0);
        pendiente.MediaSegundosDesdeSubidaHastaVeredicto.Should().BeNull();
        await Task.Delay(VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1));
        await using var cola = AbrirContexto();
        var resultado = await CrearMaterializacion(cola, cola, TimeProvider.System)
            .Handle(new MaterializarVeredictosInboundCommand(), default);
        resultado.Valor.Should().Be(1);
        (await ActividadAsync()).PorLote.Validadas.Should().Be(1);
        await using var ambas = AbrirContexto();
        var segundo = await CrearMaterializacion(ambas, ambas, TimeProvider.System, AmbasCarteras())
            .Handle(new MaterializarVeredictosInboundCommand(), default);
        segundo.Valor.Should().Be(1);
        var informe = await ActividadAsync();
        informe.PorLote.Should().Be(new DecisionesConfirmadasTce(2, 0, 0));
        informe.Manuales.Total.Should().Be(0);
        informe.RevalidacionesPorNivel.Total.Should().Be(0);
        informe.MarcasNoAplica.Should().Be(0);
        informe.OriginalesConTiempoMedible.Should().Be(2);
        informe.MediaSegundosDesdeSubidaHastaVeredicto.Should().BeGreaterThanOrEqualTo(0);
        await using var ajeno = Contexto(_otro.Id, _usuarioOtro);
        var consulta = new ObtenerRendimientoTceQueryHandler(new AutorizacionInboundQuePermite(),
            new AlcanceDatosServiceFalso(), new InvalidadorAlcanceInerte(), ajeno, ajeno, ajeno, ajeno, Usuario(),
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_usuarioLector)),
            new TenantActualAmbiental { TenantId = _lector.Id }, TimeProvider.System);
        (await consulta.Handle(new(_hoy, _hoy), default)).Should().BeNull();
    }
}
