using System.Reflection;
using CaeManager.Domain.Inbound.Senales;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.Senales;

/// <summary>
/// La señal solo nace en la base (app_inbound_senalar); aquí se fija lo único que el dominio le hace: marcarla procesada una
/// vez y nunca antes de que naciera. El respaldo en la base (disparador y CHECK) lo prueba
/// <c>SenalesInboundBajoRuntimeTests</c> en CI.
/// </summary>
public class SenalInboundTests
{
    private static readonly DateTime Creada = new(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);

    private static SenalInbound Nacida()
    {
        var senal = (SenalInbound)Activator.CreateInstance(typeof(SenalInbound), nonPublic: true)!;
        typeof(SenalInbound).GetProperty(nameof(SenalInbound.CreadaEnUtc), BindingFlags.Instance | BindingFlags.Public)!
            .SetValue(senal, Creada);
        return senal;
    }

    [Fact]
    public void No_hay_constructor_publico_porque_la_senal_solo_la_inserta_la_base()
    {
        // Mata: añadir un constructor o una factoría pública que deje a la aplicación fabricar señales.
        typeof(SenalInbound).GetConstructors(BindingFlags.Instance | BindingFlags.Public).Should().BeEmpty();
        typeof(SenalInbound).GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Where(m => m.ReturnType == typeof(SenalInbound)).Should().BeEmpty();
    }

    [Fact]
    public void Nace_sin_procesar_y_se_marca_procesada_con_el_momento()
    {
        var senal = Nacida();
        senal.EstaProcesada.Should().BeFalse();

        senal.MarcarProcesada(Creada.AddMinutes(5));

        // Mata: no escribir ProcesadaEnUtc, o escribir otro momento.
        senal.EstaProcesada.Should().BeTrue();
        senal.ProcesadaEnUtc.Should().Be(Creada.AddMinutes(5));
    }

    [Theory]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    public void Un_instante_sin_UTC_no_marca_la_senal_como_procesada(DateTimeKind tipo)
    {
        var senal = Nacida();
        var instante = DateTime.SpecifyKind(Creada.AddMinutes(5), tipo);

        var procesar = () => senal.MarcarProcesada(instante);

        procesar.Should().Throw<ArgumentException>().WithParameterName("ahoraUtc");
        senal.ProcesadaEnUtc.Should().BeNull();
    }

    [Fact]
    public void Se_procesa_una_sola_vez()
    {
        var senal = Nacida();
        senal.MarcarProcesada(Creada.AddMinutes(5));

        // Mata: quitar la guarda de EstaProcesada (la segunda marca pisaría la primera).
        var otra = () => senal.MarcarProcesada(Creada.AddMinutes(9));

        otra.Should().Throw<InvalidOperationException>();
        senal.ProcesadaEnUtc.Should().Be(Creada.AddMinutes(5));
    }

    [Fact]
    public void No_se_procesa_antes_de_nacer_pero_si_en_el_mismo_instante()
    {
        // Mata: invertir o quitar la comparación con CreadaEnUtc, o cambiar < por <=.
        var antes = () => Nacida().MarcarProcesada(Creada.AddTicks(-1));
        antes.Should().Throw<ArgumentException>();

        var mismo = Nacida();
        mismo.MarcarProcesada(Creada);
        mismo.ProcesadaEnUtc.Should().Be(Creada);
    }

    [Fact]
    public void El_tipo_es_una_lista_cerrada()
    {
        // Mata: añadir un tipo en el dominio sin su condición en app_inbound_senalar ni en CK_SenalesInbound_Tipo.
        // PerfilTrabajadorCambiado (IN-43b) entra con las dos en AnadeLecturaPerfilesDelContratoInbound.
        Enum.GetNames<TipoSenalInbound>().Should().Equal(
            nameof(TipoSenalInbound.DocumentoSubido), nameof(TipoSenalInbound.PerfilTrabajadorCambiado));
    }
}
