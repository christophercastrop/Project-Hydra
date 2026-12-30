using FluentAssertions;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    [Fact]
    public async Task Historial_de_identidad_restaura_la_funcion_y_sus_permisos_al_volver_al_7()
    {
        const string turno = "HistorialMarcaIdentidadInbound";
        const string marca = """jsonb_build_object('MarcaExtranjeroCobrable', v_actual."MarcaExtranjeroCobrable")""";
        await using var db = Contexto();
        await MigrarAsync(db, Apertura);
        var anterior = await CatalogoAsync(db);
        anterior.Should().NotContain(marca);

        await MigrarAsync(db, turno);
        var conHistorial = await CatalogoAsync(db);
        conHistorial.Should().Contain(marca);

        await MigrarAsync(db, Apertura);
        (await CatalogoAsync(db)).Should().Be(anterior);
        await MigrarAsync(db, turno);
        (await CatalogoAsync(db)).Should().Be(conHistorial);
    }
}
