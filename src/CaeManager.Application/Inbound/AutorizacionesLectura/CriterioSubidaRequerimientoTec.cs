using System.Linq.Expressions;
using CaeManager.Application.Inbound.AutorizacionesLectura.Commands.SubirDocumentoRequerimientoTec;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.TiposDocumento.Commands.CrearTipoDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Requisitos;

namespace CaeManager.Application.Inbound.AutorizacionesLectura;

internal sealed record TipoPropioParaRequerimientoTec(
    Guid Id, string Nombre, AmbitoAplicacion Ambito, bool Archivado, SensibilidadDocumental Sensibilidad, bool SoloConclusionAptitud)
{
    public static readonly Expression<Func<TipoDocumento, TipoPropioParaRequerimientoTec>> Proyeccion =
        tipo => new(tipo.Id, tipo.Nombre, tipo.AmbitoAplicacion, tipo.Archivado, tipo.Sensibilidad, tipo.SoloConclusionAptitud);

    /// <summary>Si el Tenant TCE podría leer un documento de este tipo para lo que pide con <paramref name="nombre"/>.</summary>
    public bool EsLegiblePara(string nombre) =>
        (Sensibilidad != SensibilidadDocumental.CategoriaEspecialSalud || SoloConclusionAptitud)
        && CorrespondeA(nombre);

    /// <summary>Si su nombre vale para lo que se pide: el certificado de aptitud, solo con su nombre exacto en los dos catálogos.</summary>
    public bool CorrespondeA(string nombre) =>
        NombreTipoDocumento.AdmiteVariante(nombre)
            ? NombreTipoDocumento.Corresponden(Nombre, nombre)
            : TipoDocumento.EsNombreCertificadoAptitud(nombre) && EsIdentico(nombre);

    public bool EsIdentico(string nombre) => string.Equals(Nombre, nombre, StringComparison.Ordinal);
}

/// <summary>Por qué el catálogo del Tenant TEC no da un tipo propio con el que subir lo que pide una fila.</summary>
public enum ProblemaTipoPropioTec
{
    /// <summary>
    /// No hay ningún tipo con el nombre que pide el Tenant TCE (<see cref="NombreTipoDocumento"/>) y un Administrador del Tenant TEC
    /// puede crearlo a mano en su catálogo.
    /// </summary>
    Falta,

    /// <summary>El nombre existe, pero archivado, de otro ámbito, repetido o, en el certificado de aptitud, escrito de otra forma.</summary>
    NoUtilizable,

    /// <summary>
    /// Lo que pide el Tenant TCE es el certificado de aptitud con otro nombre: ningún tipo propio le vale y se arregla en su catálogo.
    /// </summary>
    NombrePedidoNoValido,

    /// <summary>El tipo es de salud y el Tenant TCE no podría leerlo.</summary>
    DeSalud,

    /// <summary>
    /// No hay ningún tipo con ese nombre y creado a mano tampoco serviría: nacería protegido como dato de salud
    /// (<see cref="CriterioSubidaRequerimientoTec.SirveCreadoAMano"/>).
    /// </summary>
    FaltaSinRemedioPropio,
}

internal static class CriterioSubidaRequerimientoTec
{
    // La apertura requiere retirar CK_Documentos_TodosGenerales en otro turno y haber retirado
    // las versiones anteriores. No hay un ajuste del Tenant que permita adelantarla.
    internal static bool SubidaEspecificaDisponible => false;

    internal static bool ResolverDestinatario(IEnumerable<string> niveles, Guid tenant, Guid centro,
        out DestinatarioDocumento? destinatario)
    {
        destinatario = null;
        var pedidos = niveles.Select(AmbitoOriginalInbound.Pedido).ToArray();
        if (pedidos.Length == 0 || pedidos.Contains(default)) return false;
        if (pedidos.All(p => p == AmbitoDocumentoRequisito.GeneralTec)) return true;
        if (tenant == Guid.Empty || centro == Guid.Empty) return false;
        destinatario = new(tenant, pedidos.Contains(AmbitoDocumentoRequisito.EspecificoCentro) ? centro : null);
        return true;
    }

    // Lectura y subida comparten el mismo cierre. Sin niveles tampoco hay un destino acreditado.
    public static bool AdmiteDocumentoGeneral(IEnumerable<string> ambitosDocumento)
    {
        return ResolverDestinatario(ambitosDocumento, Guid.Empty, Guid.Empty, out _);
    }

    /// <summary>La causa de que <see cref="ResolverTipoPropio"/> falle con esos candidatos, o nulo si hay un tipo utilizable.</summary>
    public static ProblemaTipoPropioTec? ProblemaDelTipo(
        IEnumerable<TipoPropioParaRequerimientoTec> candidatos, string nombre, SujetoRequerimientoTec sujeto)
    {
        var lista = candidatos.ToList();
        var resuelto = ResolverTipoPropio(lista, nombre, sujeto);
        if (resuelto.EsExitoso)
            return null;
        if (EsVarianteDelCertificadoDeAptitud(nombre))
            return ProblemaTipoPropioTec.NombrePedidoNoValido;
        if (resuelto.Error == SubirDocumentoRequerimientoTecErrores.TipoDeSaludNoLegible)
            return ProblemaTipoPropioTec.DeSalud;
        // El certificado con otras mayúsculas en el catálogo propio no es ese tipo, pero tampoco se puede añadir otro: hay que revisarlo.
        return lista.Any(tipo => NombreTipoDocumento.Corresponden(tipo.Nombre, nombre))
            ? ProblemaTipoPropioTec.NoUtilizable
            : SirveCreadoAMano(nombre, sujeto) ? ProblemaTipoPropioTec.Falta : ProblemaTipoPropioTec.FaltaSinRemedioPropio;
    }

    private static bool EsVarianteDelCertificadoDeAptitud(string nombre) =>
        !NombreTipoDocumento.AdmiteVariante(nombre) && !TipoDocumento.EsNombreCertificadoAptitud(nombre);

    /// <summary>
    /// Si un tipo creado a mano con ese nombre valdría para subir. El que nace protegido como dato de salud
    /// no serviría y dejaría ocupado el nombre, que es único por Tenant propietario.
    /// </summary>
    public static bool SirveCreadoAMano(string nombre, SujetoRequerimientoTec sujeto) =>
        !AltaManualTipoDocumento.NaceriaProtegidoSinAlias(nombre, AmbitoDe(sujeto));

    private static AmbitoAplicacion AmbitoDe(SujetoRequerimientoTec sujeto) =>
        sujeto == SujetoRequerimientoTec.Trabajador ? AmbitoAplicacion.Trabajador : AmbitoAplicacion.Empresa;

    /// <summary>
    /// El tipo con el que se da de alta un documento nuevo: el activo de nombre idéntico o, si no lo hay, el único que corresponde.
    /// </summary>
    public static Result<Guid> ResolverTipoPropio(
        IEnumerable<TipoPropioParaRequerimientoTec> candidatos, string nombre, SujetoRequerimientoTec sujeto)
    {
        if (EsVarianteDelCertificadoDeAptitud(nombre))
            return Result.Fallo<Guid>(SubirDocumentoRequerimientoTecErrores.NombrePedidoNoValido(nombre));

        var ambito = AmbitoDe(sujeto);
        // Con el certificado de aptitud escrito de otra forma en el catálogo propio, el tipo existe pero no vale: no se pide añadir otro.
        var delNombre = candidatos.Where(tipo => NombreTipoDocumento.Corresponden(tipo.Nombre, nombre)).ToList();
        var utilizables = delNombre.Where(tipo => tipo.CorrespondeA(nombre) && !tipo.Archivado && tipo.Ambito == ambito).ToList();
        if (utilizables.Where(tipo => tipo.EsIdentico(nombre)).ToList() is { Count: > 0 } identicos)
            utilizables = identicos;
        if (utilizables.Count != 1)
            return Result.Fallo<Guid>(SubirDocumentoRequerimientoTecErrores.TipoSinCorrespondencia(
                nombre, utilizables.Count, existeNoUtilizable: delNombre.Count > utilizables.Count,
                sirveCreadoAMano: SirveCreadoAMano(nombre, sujeto)));

        var tipo = utilizables[0];
        return tipo.EsLegiblePara(nombre)
            ? Result.Exito(tipo.Id)
            : Result.Fallo<Guid>(SubirDocumentoRequerimientoTecErrores.TipoDeSaludNoLegible);
    }
}
