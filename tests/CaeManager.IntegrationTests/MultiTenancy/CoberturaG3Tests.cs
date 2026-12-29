using FluentAssertions;

namespace CaeManager.IntegrationTests.MultiTenancy;

public class CoberturaG3Tests
{
    private sealed class PeticionNueva;
    private sealed class Control;

    [Fact]
    public void El_recurso_publico_solo_contiene_huellas()
    {
        using var recurso = typeof(CoberturaG3).Assembly.GetManifestResourceStream("ExcepcionesAislamientoG3")!;
        using var lector = new StreamReader(recurso);
        while (lector.ReadLine() is { } linea)
            linea.Should().MatchRegex("^[A-F0-9]{64}$");
        CoberturaG3.LeerExcepciones().Should().NotBeEmpty();
    }

    [Fact]
    public void El_fallo_identifica_la_peticion_nueva_por_su_nombre_completo()
    {
        var verificadas = new HashSet<Type> { typeof(Control) };
        var peticiones = new HashSet<Type>(verificadas) { typeof(PeticionNueva) };
        Action verificar = () => CoberturaG3.VerificarParticion(peticiones, verificadas, new HashSet<string>());
        verificar.Should().Throw<Exception>().WithMessage($"*{typeof(PeticionNueva).FullName}*");
    }

    [Fact]
    public void Sustituir_una_huella_sin_subir_el_recuento_tambien_falla()
    {
        var huellas = CoberturaG3.LeerExcepciones().Order(StringComparer.Ordinal).ToArray();
        huellas[0] = new string('0', 64);
        Action sustituir = () => CoberturaG3.ValidarRegistro(string.Join("\n", huellas) + "\n");
        sustituir.Should().Throw<Exception>().WithMessage("*retiradas revisadas*");
    }
}
