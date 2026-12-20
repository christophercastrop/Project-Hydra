namespace CaeManager.Application.Common;

/// <summary>
/// Marcador: este <see cref="ICommand"/> lo ejecuta también el rol ControlAcceso (la portería del Tenant TCE), además de los
/// roles con escritura. <c>AutorizacionEscrituraBehavior</c> lo deja pasar a esos roles y a ninguno más: Consulta, Cliente, un
/// rol nulo o uno desconocido siguen denegados, y la portería sigue sin ejecutar cualquier otro comando del Tenant.
///
/// Decisión del 2026-11-23 (opción B, frente a reutilizar <see cref="IComandoDeAutoservicio"/>): registrar una entrada o una
/// salida escribe un dato del Tenant, la bitácora <c>RegistrosAcceso</c>, que leen otros. No cumple la segunda condición del
/// autoservicio y no puede llevar ese marcador.
///
/// Lo que el comando tiene que cumplir para llevarlo, las tres cosas a la vez:
/// <list type="number">
/// <item>Es un acto de portería: registrar el paso de una persona por un Centro.</item>
/// <item>El handler exige <c>CapacidadInbound.ControlarAcceso</c> y, para el rol ControlAcceso, solo en un Centro que el Gestor
/// CAE le asignó (<c>UsuarioControlAccesoCentro</c>); fuera de él deniega igual que sin capacidad. Este marcador abre el rol,
/// no el Centro. El handler comprueba la asignación o la cartera también en la salida manual.</item>
/// <item>No lee ni devuelve contratos, documentos ni validación (el rol no tiene <c>LeerInbound</c>).</item>
/// </list>
///
/// No abre nada a las sesiones privilegiadas de plataforma: el behavior las decide antes que el rol. Una cuenta tiene un solo
/// rol, y el behavior decide por el rol efectivo, uno solo por petición; la excepción vale cuando ese rol es exactamente
/// ControlAcceso, sin combinar con ningún otro.
///
/// Sin miembros a propósito, igual que <see cref="IComandoDeAutoservicio"/>: la lista es explícita y la congela
/// <c>ComandosDeControlAccesoInventariadosTests</c> (Architecture.Tests) incluye la entrada, la salida con QR
/// y la salida manual de una estancia abierta.
/// </summary>
public interface IComandoDeControlAcceso;
