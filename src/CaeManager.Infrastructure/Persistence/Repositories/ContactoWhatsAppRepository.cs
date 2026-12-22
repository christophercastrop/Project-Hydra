using CaeManager.Domain.Comunicaciones;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class ContactoWhatsAppRepository(CaeManagerDbContext dbContext) : IContactoWhatsAppRepository
{
    /// <summary>Releído de la base: quien reasigna el teléfono decide comparando con el Cliente empresarial guardado, no con el cargado.</summary>
    public async Task<ContactoWhatsApp?> ObtenerPorTelefonoAsync(string telefono, CancellationToken cancellationToken = default) =>
        (await dbContext.ListarActualesAsync(dbContext.ContactosWhatsApp, c => c.Telefono == telefono, cancellationToken)).FirstOrDefault();

    public void Agregar(ContactoWhatsApp contacto) => dbContext.ContactosWhatsApp.Add(contacto);
}
