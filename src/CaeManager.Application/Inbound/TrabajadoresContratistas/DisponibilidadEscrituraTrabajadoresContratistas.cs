using CaeManager.Application.Inbound.ConsentimientoLectura;

namespace CaeManager.Application.Inbound.TrabajadoresContratistas;

/// <summary>
/// Dónde puede el Tenant TCE dar de alta y corregir Trabajadores de sus Empresas contratistas, y ver el DNI de los que están
/// por confirmar. Tiene su propia opción, apagada si falta, y la regla de despliegue de
/// <see cref="DisponibilidadAutorizacionUnica"/>: con el identificador «produccion», o con dos valores distintos a la vez,
/// está siempre cerrada, aunque alguien encienda la opción. Abrir producción es un cambio expreso de esa regla.
/// </summary>
/// <remarks>
/// Es un control de la aplicación: las funciones de la base no conocen el despliegue. Encender la autorización única no
/// enciende esta opción, ni al revés.
/// </remarks>
public sealed class DisponibilidadEscrituraTrabajadoresContratistas(
    string entorno, Func<string?> leerOpcion, Func<string?> leerDespliegue)
{
    public const string Clave = "Inbound:TrabajadoresContratistas:EscrituraHabilitada";

    private readonly DisponibilidadAutorizacionUnica _regla = new(entorno, leerOpcion, leerDespliegue);

    public bool Disponible => _regla.Disponible;
}