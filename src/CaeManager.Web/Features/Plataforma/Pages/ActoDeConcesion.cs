using CaeManager.Domain.Plataforma;

namespace CaeManager.Web.Features.Plataforma.Pages;

internal sealed record ActoDeConcesion(CapacidadPrivilegio Capacidad, string Sufijo, string Gestion, string Apertura)
{
    internal bool EsSoporte => Capacidad != CapacidadPrivilegio.Aprovisionamiento;
    internal string RutaGestion => "/plataforma/conceder-aprovisionamiento" + Sufijo;
    internal string RutaApertura => "/plataforma/abrir-aprovisionamiento" + Sufijo;

    internal static ActoDeConcesion? Para(string? acto) => acto switch
    {
        null or "" => new(CapacidadPrivilegio.Aprovisionamiento, "", "GestionTitulo", "AperturaTitulo"),
        "administrador" => new(CapacidadPrivilegio.ConcesionAdministrador, "?acto=administrador", "GestionAdministrador", "AbrirAdministrador"),
        "revocacion" => new(CapacidadPrivilegio.RevocacionOperadorCaeExterno, "?acto=revocacion", "GestionRevocacion", "AbrirRevocacion"),
        _ => null
    };
}
