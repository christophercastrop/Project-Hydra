using System.Linq.Expressions;
using CaeManager.Application.Inbound.AutorizacionesLectura.Commands.SubirDocumentoRequerimientoTec;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Requisitos;

namespace CaeManager.Application.Inbound.AutorizacionesLectura;

internal sealed record TipoPropioParaRequerimientoTec(
    Guid Id, string Nombre, AmbitoAplicacion Ambito, bool Archivado, SensibilidadDocumental Sensibilidad, bool SoloConclusionAptitud,
    GrupoTipoDocumento? Grupo)
{
    public static readonly Expression<Func<TipoDocumento, TipoPropioParaRequerimientoTec>> Proyeccion =
        tipo => new(tipo.Id, tipo.Nombre, tipo.AmbitoAplicacion, tipo.Archivado, tipo.Sensibilidad, tipo.SoloConclusionAptitud, tipo.Grupo);

    public bool EsLegible => Sensibilidad != SensibilidadDocumental.CategoriaEspecialSalud || SoloConclusionAptitud;

    public bool AdmiteTolerancia =>
        ReglaToleranciaRequisito.AdmiteTolerancia(Grupo, Sensibilidad == SensibilidadDocumental.CategoriaEspecialSalud);
}

internal static class CriterioSubidaRequerimientoTec
{
    public static bool AdmiteDocumentoGeneral(IEnumerable<string> ambitosDocumento) =>
        ambitosDocumento.All(ambito => string.Equals(ambito, nameof(AmbitoDocumentoRequisito.GeneralTec), StringComparison.Ordinal));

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
