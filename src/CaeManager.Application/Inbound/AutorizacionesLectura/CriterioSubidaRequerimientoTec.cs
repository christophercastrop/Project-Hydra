using System.Linq.Expressions;
using CaeManager.Application.Inbound.AutorizacionesLectura.Commands.SubirDocumentoRequerimientoTec;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Requisitos;

namespace CaeManager.Application.Inbound.AutorizacionesLectura;

internal sealed record TipoPropioParaRequerimientoTec(
    Guid Id, string Nombre, AmbitoAplicacion Ambito, bool Archivado, SensibilidadDocumental Sensibilidad, bool SoloConclusionAptitud)
{
    public static readonly Expression<Func<TipoDocumento, TipoPropioParaRequerimientoTec>> Proyeccion =
        tipo => new(tipo.Id, tipo.Nombre, tipo.AmbitoAplicacion, tipo.Archivado, tipo.Sensibilidad, tipo.SoloConclusionAptitud);

    public bool EsLegible => Sensibilidad != SensibilidadDocumental.CategoriaEspecialSalud || SoloConclusionAptitud;
}

/// <summary>Por qué el catálogo del Tenant TEC no da un tipo propio con el que subir lo que pide una fila.</summary>
public enum ProblemaTipoPropioTec
{
    /// <summary>No hay ningún tipo con el nombre exacto que pide el Tenant TCE.</summary>
    Falta,

    /// <summary>El nombre existe, pero archivado, de otro ámbito o repetido.</summary>
    NoUtilizable,

    /// <summary>El tipo es de salud y el Tenant TCE no podría leerlo.</summary>
    DeSalud,
}

internal static class CriterioSubidaRequerimientoTec
{
    public static bool AdmiteDocumentoGeneral(IEnumerable<string> ambitosDocumento) =>
        ambitosDocumento.All(ambito => string.Equals(ambito, nameof(AmbitoDocumentoRequisito.GeneralTec), StringComparison.Ordinal));

    /// <summary>La causa de que <see cref="ResolverTipoPropio"/> falle con esos candidatos, o nulo si hay un tipo utilizable.</summary>
    public static ProblemaTipoPropioTec? ProblemaDelTipo(
        IEnumerable<TipoPropioParaRequerimientoTec> candidatos, string nombre, SujetoRequerimientoTec sujeto)
    {
        var lista = candidatos.ToList();
        var resuelto = ResolverTipoPropio(lista, nombre, sujeto);
        if (resuelto.EsExitoso)
            return null;
        if (resuelto.Error == SubirDocumentoRequerimientoTecErrores.TipoDeSaludNoLegible)
            return ProblemaTipoPropioTec.DeSalud;
        return lista.Any(tipo => string.Equals(tipo.Nombre, nombre, StringComparison.Ordinal))
            ? ProblemaTipoPropioTec.NoUtilizable : ProblemaTipoPropioTec.Falta;
    }

    public static Result<Guid> ResolverTipoPropio(
        IEnumerable<TipoPropioParaRequerimientoTec> candidatos, string nombre, SujetoRequerimientoTec sujeto)
    {
        var ambito = sujeto == SujetoRequerimientoTec.Trabajador ? AmbitoAplicacion.Trabajador : AmbitoAplicacion.Empresa;
        var delNombre = candidatos.Where(tipo => string.Equals(tipo.Nombre, nombre, StringComparison.Ordinal)).ToList();
        var utilizables = delNombre.Where(tipo => !tipo.Archivado && tipo.Ambito == ambito).ToList();
        if (utilizables.Count != 1)
            return Result.Fallo<Guid>(SubirDocumentoRequerimientoTecErrores.TipoSinCorrespondencia(
                nombre, utilizables.Count, existeNoUtilizable: delNombre.Count > utilizables.Count));

        var tipo = utilizables[0];
        return tipo.EsLegible
            ? Result.Exito(tipo.Id)
            : Result.Fallo<Guid>(SubirDocumentoRequerimientoTecErrores.TipoDeSaludNoLegible);
    }
}
