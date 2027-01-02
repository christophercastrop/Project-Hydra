using CaeManager.Application.Inbound.ConsentimientoLectura;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ConsentimientoLectura;

public partial class ConsentimientoLecturaHandlersTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Continuar_sin_autorizar_exige_releer_si_cambia_la_necesidad_de_elegir_Empresa(bool apareceOtra)
    {
        var otra = EmpresaPropia with { EmpresaId = Guid.NewGuid(), RazonSocial = "Segunda Empresa propia" };
        if (!apareceOtra)
            _repositorio.Propias.Add(otra);

        var oferta = await PrimerAcceso(Admin(), Habilitada).Handle(new(), default);
        var mostrada = apareceOtra
            ? oferta!.Autorizante!
            : oferta!.OpcionesAutorizantes.Single(e => e.EmpresaId == EmpresaPropia.EmpresaId);
        mostrada.RequiereEleccion.Should().Be(!apareceOtra);

        if (apareceOtra)
            _repositorio.Propias.Add(otra);
        else
            _repositorio.Propias.Remove(otra);

        var resultado = await Continuar(Admin()).Handle(Continuacion() with { AutorizanteMostrada = mostrada }, default);
        resultado.Error.Codigo.Should().Be(ConsentimientoLecturaErrores.TextoCambiado.Codigo);
        _repositorio.Continuaciones.Should().BeEmpty();
        _repositorio.Consentimientos.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }
}
