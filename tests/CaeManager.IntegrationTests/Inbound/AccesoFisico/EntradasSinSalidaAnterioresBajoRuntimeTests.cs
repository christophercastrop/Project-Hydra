using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;
using FluentAssertions;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AccesoFisico;

/// <summary>
/// Las entradas sin salida anteriores al periodo de la bitácora, bajo <c>cae_app_runtime</c> con contexto firmado: se traducen a
/// SQL, dan lo mismo que el listado de esos días y no cruzan Tenants ni cartera. La regla la prueba
/// <c>ObtenerBitacoraIngresosQueryTests</c>.
/// </summary>
public class EntradasSinSalidaAnterioresBajoRuntimeTests : EscenarioAccesoInbound
{
    [Fact]
    public async Task Cada_Tenant_TCE_cuenta_y_ve_solo_sus_entradas_anteriores_sin_salida()
    {
        // La siembra deja una entrada ayer a las 8 con su salida a las 11. Se añade a cada uno una entrada anterior que no la tiene.
        var norte = await SembrarAccesoAsync(Tce, Tec, "Norte", "Ana");
        var sur = await SembrarAccesoAsync(OtroTce, OtroTec, "Sur", "Luis");
        var delNorte = await EntrarSinSalirAsync(Tce, Tec, norte, "Ana Norte", dias: 3);
        var masAntigua = await EntrarSinSalirAsync(Tce, Tec, norte, "Ana Norte", dias: 5);
        var delSur = await EntrarSinSalirAsync(OtroTce, OtroTec, sur, "Luis Sur", dias: 4);

        var enNorte = await AnterioresAsync(Tce);
        var enSur = await AnterioresAsync(OtroTce);

        enNorte.Total.Should().Be(2);
        enNorte.Entradas.Select(e => (e.EntradaId, e.Trabajador, e.Centro, e.EmpresaContratista)).Should().Equal(
            (delNorte, "Ana Norte", "Nave Norte", "Montajes Norte"), (masAntigua, "Ana Norte", "Nave Norte", "Montajes Norte"));
        enSur.Total.Should().Be(1);
        enSur.Entradas.Should().ContainSingle().Which.EntradaId.Should().Be(delSur);
        (await AnterioresAsync(Tce, [norte.Contrato.ClienteEmpresarialId])).Total.Should().Be(2);
        (await AnterioresAsync(Tce, [])).Should().BeEquivalentTo(EntradasSinSalidaAnterioresDto.Vacio, "cartera vacía");
        (await AnterioresAsync(Tce, [sur.Contrato.ClienteEmpresarialId])).Total.Should().Be(0, "un Cliente empresarial de otro Tenant no abre nada");

        await using var contexto = Runtime(Tce);
        var listado = await new ObtenerBitacoraIngresosQueryHandler(contexto, contexto, contexto, contexto, new AlcanceDatosServiceFalso(),
                new AutorizacionInbound(Tce.UsuarioActual), Tce.UsuarioActual)
            .Handle(new ObtenerBitacoraIngresosQuery(Desde: Hoy.AddDays(-366), Hasta: Hoy.AddDays(-1)), CancellationToken.None);
        listado.Ingresos.TotalElementos.Should().Be(3, "control: la entrada con salida también está en esos días");
        listado.EntradasSinSalida.Should().Be(enNorte.Total);
    }

    private async Task<EntradasSinSalidaAnterioresDto> AnterioresAsync(Sesion sesion, IReadOnlyList<Guid>? cartera = null)
    {
        await using var contexto = Runtime(sesion);
        return await new ObtenerEntradasSinSalidaAnterioresQueryHandler(contexto, contexto, contexto, contexto,
                new AlcanceDatosServiceFalso(clienteIds: cartera), new AutorizacionInbound(sesion.UsuarioActual), sesion.UsuarioActual)
            .Handle(new(new ObtenerBitacoraIngresosQuery(Desde: Hoy, Hasta: Hoy), ConEntradas: true), CancellationToken.None);
    }

    private async Task<Guid> EntrarSinSalirAsync(Sesion tce, Sesion tec, Acceso acceso, string nombre, int dias)
    {
        await using var contexto = Runtime(tce);
        var entrada = RegistroAcceso.Registrar(TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb,
            new RegistroAcceso.LugarRegistroAcceso(acceso.Contrato.CentroId, acceso.Contrato.Id, acceso.Contrato.EmpresaContratistaId),
            new RegistroAcceso.Sujeto(acceso.Credencial.Id, tec.Id, acceso.Trabajador, nombre),
            VeredictoRegistroAcceso.Autorizado, DiaDeNegocio.InicioEnUtc(Hoy.AddDays(-dias)).AddHours(8), DateTime.UtcNow, tce.Usuario, null, Guid.NewGuid());
        contexto.RegistrosAcceso.Add(entrada);
        await contexto.SaveChangesAsync();
        return entrada.Id;
    }
}
