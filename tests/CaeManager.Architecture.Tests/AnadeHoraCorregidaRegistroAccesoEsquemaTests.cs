using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// B-2: la marca de hora corregida de <c>RegistrosAcceso</c>, sin base de datos. La persistencia de la salida corregida
/// bajo <c>cae_app_runtime</c> la prueba <c>RegistrarAccesoBajoRuntimeTests</c> en CI.
/// </summary>
public class AnadeHoraCorregidaRegistroAccesoEsquemaTests
{
    [Fact]
    public void Up_solo_anade_la_columna_booleana_obligatoria_con_false_por_defecto()
    {
        // Mata: columna anulable o sin valor por defecto, que rompería el alta de la ranura anterior del relevo.
        var up = new AnadeHoraCorregidaRegistroAcceso().UpOperations;

        var columna = up.Should().ContainSingle().Which.Should().BeOfType<AddColumnOperation>().Subject;
        columna.Table.Should().Be("RegistrosAcceso");
        columna.Name.Should().Be("HoraCorregida");
        columna.ClrType.Should().Be<bool>();
        columna.ColumnType.Should().Be("boolean");
        columna.IsNullable.Should().BeFalse();
        columna.DefaultValue.Should().Be(false);
    }

    [Fact]
    public void Down_quita_exactamente_la_columna_que_anade_Up()
    {
        var down = new AnadeHoraCorregidaRegistroAcceso().DownOperations;

        var columna = down.Should().ContainSingle().Which.Should().BeOfType<DropColumnOperation>().Subject;
        columna.Table.Should().Be("RegistrosAcceso");
        columna.Name.Should().Be("HoraCorregida");
    }

    [Fact]
    public void El_modelo_de_la_migracion_lleva_la_marca_con_false_por_defecto()
    {
        var registro = new AnadeHoraCorregidaRegistroAcceso().TargetModel
            .FindEntityType("CaeManager.Domain.Inbound.AccesoFisico.RegistroAcceso");

        registro.Should().NotBeNull();
        var propiedad = registro!.FindProperty("HoraCorregida");
        propiedad.Should().NotBeNull();
        propiedad!.ClrType.Should().Be<bool>();
        propiedad.IsNullable.Should().BeFalse();
        propiedad["Relational:DefaultValue"].Should().Be(false);
    }
}
