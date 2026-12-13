using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Web.Features.Inbound.Validacion;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Architecture.Tests;

public class AcreditacionLoteInboundTests
{
    [Fact]
    public void Nadie_implementa_ni_registra_todavia_la_acreditacion_del_lote_Inbound()
    {
        var puerto = typeof(IAcreditacionLoteInbound);
        // Application declara el puerto y lo admite como dependencia opcional en la cola y en el alta.
        puerto.Assembly.GetTypes().Where(t => t != puerto && puerto.IsAssignableFrom(t)).Should().BeEmpty();
        new ServiceCollection().AddApplication().Should().NotContain(d => d.ServiceType == puerto);

        // Fuera de Application, tanto implementar el puerto como registrarlo (incluso con una fábrica)
        // exige una referencia al tipo en los metadatos del ensamblado.
        foreach (var ensamblado in new[] { typeof(ProteccionLoteInbound).Assembly, typeof(ServicioValidacionInboundConBackend).Assembly })
        {
            using var archivo = File.OpenRead(ensamblado.Location);
            using var lector = new PEReader(archivo);
            var metadatos = lector.GetMetadataReader();
            var referencias = metadatos.TypeReferences.Select(metadatos.GetTypeReference)
                .Select(t => $"{metadatos.GetString(t.Namespace)}.{metadatos.GetString(t.Name)}");
            referencias.Should().NotContain(puerto.FullName!, $"{ensamblado.GetName().Name} debe mantener cerrado el lote hasta B-26");
        }
    }
}
