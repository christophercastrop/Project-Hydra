using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Documentos.Commands.ApuntarArchivoSubido;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Documentos;

public class ApuntarArchivoSubidoCommandHandlerTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private readonly RegistroFalso _registro = new();

    [Fact]
    public async Task Apunta_la_clave_en_el_Tenant_activo()
    {
        var clave = $"{Tenant:N}/a.pdf";

        (await Apuntar(Tenant, clave)).EsExitoso.Should().BeTrue();

        _registro.Apuntados.Should().Equal((Tenant, clave));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sin_Tenant_o_con_la_carpeta_de_otro_no_apunta_nada(bool sinTenant)
    {
        var resultado = await Apuntar(sinTenant ? null : Guid.NewGuid(), $"{Tenant:N}/a.pdf");

        resultado.EsFallido.Should().BeTrue();
        _registro.Apuntados.Should().BeEmpty();
    }

    private Task<CaeManager.Domain.Common.Result> Apuntar(Guid? tenant, string clave) =>
        new ApuntarArchivoSubidoCommandHandler(new TenantFijo(tenant), _registro).Handle(new(clave), CancellationToken.None);

    private sealed class TenantFijo(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    private sealed class RegistroFalso : IRegistroArchivosPendientes
    {
        public List<(Guid, string)> Apuntados { get; } = [];

        public Task<bool> ReservarParaPurgaAsync(Guid tenantId, string clave, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task ApuntarAsync(Guid tenantId, string clave, CancellationToken cancellationToken)
        {
            Apuntados.Add((tenantId, clave));
            return Task.CompletedTask;
        }
    }
}
