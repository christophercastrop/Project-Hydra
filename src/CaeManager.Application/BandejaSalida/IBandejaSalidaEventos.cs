namespace CaeManager.Application.BandejaSalida;

/// <summary>
/// Puerto del productor: añade el hecho a la <b>misma unidad de trabajo</b> que el cambio de dominio que lo produce. No guarda
/// por su cuenta: el <c>IUnitOfWork.SaveChangesAsync</c> del comando confirma los dos o ninguno (diseño REC-022, § 5.1). Un
/// comando que registre un evento y no guarde no deja nada.
///
/// <para>
/// Es un puerto transversal, como <c>IUnitOfWork</c>, no la persistencia de una feature: lo usa cualquier comando que
/// produzca un hecho. El Tenant propietario del evento es el de la escritura (lo sella el interceptor), nunca uno que pase el
/// llamador.
/// </para>
/// </summary>
public interface IBandejaSalidaEventos
{
    void Registrar(IEventoDominio evento);
}
