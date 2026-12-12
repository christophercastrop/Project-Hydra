using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Inbound.Requisitos.Queries;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Web.Features.Inbound;
using CaeManager.Web.Features.Inbound.Plantillas.Servicios;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

public class UsoDePlantillasRequisitosTests
{
    [Fact]
    public async Task El_servicio_registrado_cuenta_contratos_distintos_y_distingue_cero_de_sin_dato()
    {
        var usada = new PlantillaRequisitosResumenDto(Guid.NewGuid(), TipoPlantillaRequisitos.PorActividad, Guid.NewGuid(), true, 1, Guid.NewGuid());
        var libre = usada with { Id = Guid.NewGuid(), ReferenciaId = Guid.NewGuid() };
        var consulta = new ConsultaDePrueba(usada.Id);
        var servicios = new ServiceCollection();
        servicios.AddSingleton<IMediator, Mediator>();
        servicios.AddSingleton<IRequestHandler<ObtenerContratosAccesoQuery, IReadOnlyList<ContratoAccesoDto>>>(consulta);
        InboundServicios.Registrar(servicios);
        await using var proveedor = servicios.BuildServiceProvider();
        await using var ambito = proveedor.CreateAsyncScope();
        var servicio = ambito.ServiceProvider.GetRequiredService<IUsoDePlantillasRequisitos>();

        var usos = await servicio.ContratosPorPlantillaAsync([usada, libre]);
        usos.Should().Contain(usada.Id, 2).And.Contain(libre.Id, 0);

        consulta.SinContratos = true;
        var sinContratos = await servicio.ContratosPorPlantillaAsync([usada, libre]);
        sinContratos.Should().Contain(usada.Id, 0).And.Contain(libre.Id, 0);

        // Fuera del lado de gestión los contratos llegan sin su uso: «sin dato», ni cero ni un fallo de la pantalla.
        consulta.SinContratos = false;
        consulta.SinUso = true;
        var sinUso = await servicio.ContratosPorPlantillaAsync([usada, libre]);
        sinUso.Should().BeEmpty();

        consulta.Falla = true;
        var sinDato = await servicio.ContratosPorPlantillaAsync([usada, libre]);
        sinDato.Should().BeEmpty();
    }

    private sealed class ConsultaDePrueba(Guid plantillaId) : IRequestHandler<ObtenerContratosAccesoQuery, IReadOnlyList<ContratoAccesoDto>>
    {
        public bool Falla { get; set; }
        public bool SinContratos { get; set; }
        public bool SinUso { get; set; }

        public Task<IReadOnlyList<ContratoAccesoDto>> Handle(ObtenerContratosAccesoQuery request, CancellationToken cancellationToken)
        {
            if (Falla)
                throw new InvalidOperationException("Lectura de contratos no disponible.");
            if (SinContratos)
                return Task.FromResult<IReadOnlyList<ContratoAccesoDto>>([]);

            var contrato = new ContratoAccesoDto(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                new DateOnly(2026, 1, 1), null, null, true, true, null, Guid.NewGuid(), EstadoContratoAcceso.Activo,
                TipoContratoAcceso.Recurrente, PropiaActividadContrato.Si, 1, null, null, null, [])
            {
                PlantillaIds = SinUso ? null : request.Plantillas?.Where(p => p.Id == plantillaId).Select(p => p.Id).ToArray(),
            };
            return Task.FromResult<IReadOnlyList<ContratoAccesoDto>>([contrato, contrato, contrato with { Id = Guid.NewGuid() }]);
        }
    }
}
