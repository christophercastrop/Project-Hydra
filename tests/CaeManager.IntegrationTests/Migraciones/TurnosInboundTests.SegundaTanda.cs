using FluentAssertions;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    private async Task ComprobarIdaYVueltaAsync(string anterior, string turno, params string[] marcas)
    {
        await using var db = Contexto();
        await MigrarAsync(db, anterior);
        var antes = await CatalogoAsync(db);
        foreach (var marca in marcas) antes.Should().NotContain(marca);

        await MigrarAsync(db, turno);
        var despues = await CatalogoAsync(db);
        foreach (var marca in marcas) despues.Should().Contain(marca);

        await MigrarAsync(db, anterior);
        (await CatalogoAsync(db)).Should().Be(antes);
        await MigrarAsync(db, turno);
        (await CatalogoAsync(db)).Should().Be(despues);
    }

    [Fact]
    public Task AcotaPeriodoEnContratoGeneral_restaura_el_catalogo_y_admite_reaplicacion() =>
        ComprobarIdaYVueltaAsync("ViaDeAltaCentro", "AcotaPeriodoEnContratoGeneral",
            "CK_ContratosAcceso_PeriodoEnGeneral", "InicioGeneralSiAcotado", "FinGeneralSiAcotado");

    [Fact]
    public Task RectificaEntradaInbound_restaura_el_catalogo_y_admite_reaplicacion() =>
        ComprobarIdaYVueltaAsync("AcotaPeriodoEnContratoGeneral", "RectificaEntradaInbound",
            "UX_RegistrosAcceso_Rectificacion", "TR_RegistrosAcceso_Rectificacion", "EntradaRectificadaId");

    [Fact]
    public Task ConservaFinPorCierre_restaura_el_catalogo_y_admite_reaplicacion() =>
        ComprobarIdaYVueltaAsync("RectificaEntradaInbound", "ConservaFinPorCierre",
            "FinPorCierre", "TR_ContratosAcceso_FinAsignaciones", "TR_AsignacionesTrabajadorContrato_ProtegerFin");

    [Fact]
    public Task DistingueAmbitoOriginalInbound_restaura_el_catalogo_y_admite_reaplicacion() =>
        ComprobarIdaYVueltaAsync("ConservaFinPorCierre", "DistingueAmbitoOriginalInbound",
            "app_inbound_tec_veredictos_v5", "GeneralesAdmitidos", "\"AmbitoOriginal\" integer");

    [Fact]
    public Task PreparaCertificadoPosteriorInbound_restaura_el_catalogo_y_admite_reaplicacion() =>
        ComprobarIdaYVueltaAsync("DistingueAmbitoOriginalInbound", "PreparaCertificadoPosteriorInbound",
            "autorizado_dpd constant boolean := false");
}
