using CaeManager.Application.Centros;
using CaeManager.Application.Importacion;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Importacion;

/// <summary>
/// Un Centro importado nace con los mismos requisitos documentales que uno dado de alta en la pantalla; el que ya existía
/// conserva los suyos. La plantilla maestra lo prueba en <see cref="EjecutarImportacionMaestraTests"/>.
/// </summary>
public class RequisitosMinimosDeCentroImportadoTests
{
    [Fact]
    public async Task La_Combinada_da_los_requisitos_minimos_solo_a_los_Centros_que_crea()
    {
        var escenario = new EscenarioImportacionCombinada();
        var propia = new Empresa("Empresa Propia S.L.");
        var cliente = Empresa.CrearComoCliente("Cliente Uno S.A.", "A58818501", esCritico: false, notas: null, ejecutivoUsuarioId: null);
        escenario.EmpresaRepositorio.Empresas.AddRange([propia, cliente]);
        escenario.CentrosContexto.ListaCentros.Add(new Centro(cliente.Id, propia.Id, "Centro Previo"));
        var minimos = SembrarCatalogo(escenario.TiposDocumento.ListaTiposDocumento);

        await escenario.EjecutarAsync(EscenarioImportacionCombinada.Plan(centros:
            [Fila("Centro Previo", yaExiste: true, 2), Fila("Centro A", yaExiste: false, 3), Fila("Centro B", yaExiste: false, 4)]));

        escenario.CentroRepositorio.Centros.Should().HaveCount(2);
        escenario.CentroRepositorio.Centros.Should().OnlyContain(c => c.ViaAlta == ViaAltaCentro.Outbound);
        escenario.RequisitosDeCentro.Relaciones.Should().OnlyContain(r => r.Incluido)
            .And.Subject.Select(r => (r.CentroId, r.TipoDocumentoId)).Should().BeEquivalentTo(
                escenario.CentroRepositorio.Centros.SelectMany(c => minimos.Select(t => (c.Id, t))));
    }

    /// <summary>Los cuatro mínimos y otro tipo que no lo es. Devuelve los Id de los mínimos.</summary>
    internal static IReadOnlyList<Guid> SembrarCatalogo(List<TipoDocumento> catalogo)
    {
        var minimos = RequisitosMinimosDeCentro.Nombres
            .Select((nombre, i) => new TipoDocumento(nombre, null, false, i, AmbitoAplicacion.Trabajador)).ToList();
        catalogo.AddRange([.. minimos, new TipoDocumento("Otro documento", null, false, 9, AmbitoAplicacion.Trabajador)]);
        return minimos.ConvertAll(t => t.Id);
    }

    private static CentroImportadoDto Fila(string nombre, bool yaExiste, int fila) =>
        new(nombre, "Cliente Uno S.A.", "Empresa Propia S.L.", null, null, null, null, yaExiste, fila);
}
