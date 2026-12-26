using System.Text.Json;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Domain.Facturacion;

namespace CaeManager.Application.Dashboard;

public record TarifaAplicadaCuadro(Guid EmpresaId, ConceptoFacturable Concepto, decimal PrecioUnitario, string MonedaIso);
public record FotoCierreMensual(MedicionCuadroDireccion Medicion, IReadOnlyList<TarifaAplicadaCuadro> TarifasAplicadas)
{
    public string Serializar() => JsonSerializer.Serialize(this);
    public static FotoCierreMensual Leer(string json) => JsonSerializer.Deserialize<FotoCierreMensual>(json)
        ?? throw new InvalidOperationException("La foto mensual no contiene datos.");

    /// <summary>Las unidades que el Operador CAE cobra por <paramref name="concepto"/>; null si el cierre no las midió.</summary>
    public int? UnidadesDe(Domain.Dashboard.ConceptoTarifaOperadorCae concepto) => ValoracionOperadorCae.UnidadesDe(Medicion, concepto);

    /// <summary>La foto con las unidades contadas solo en la vigencia del Operador; el resto de cifras son las del mes entero.</summary>
    public FotoCierreMensual AcotadaA(UnidadesOperadorCae unidades) => this with { Medicion = ValoracionOperadorCae.AcotadaA(Medicion, unidades) };

    /// <summary>Gestiones completadas en el mes; null si el cierre no las midió.</summary>
    public int? GestionesCompletadas() => Medicion.GestionesCompletadas;
}
