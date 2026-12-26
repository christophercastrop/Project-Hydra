using CaeManager.Application.Common;
using CaeManager.Application.DocumentosIa;
using CaeManager.Application.Tests.Common;
using CaeManager.Domain.DocumentosIa;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.DocumentosIa;

/// <summary>
/// D3 (decisión del propietario del producto): un fallo transitorio no debe
/// generar un evento de Sentry por intento — solo al agotar los reintentos,
/// con el historial adjunto. Un fallo definitivo (FileNotFoundException) no
/// tiene reintentos que agotar, así que alerta de inmediato. Son dos
/// propiedades distintas, verificadas por separado.
/// </summary>
public class SeguimientoReintentosAnalisisIaTests
{
    private const string TextoPrivado = "Documento de Persona Sintética, NIF TEST0002B, ruta archivo-empresa";

    private static TrabajoAnalisisDocumento CrearTrabajo() =>
        new(Guid.NewGuid(), Guid.NewGuid(), TipoAnalisisDocumento.VerificacionIa);

    [Fact]
    public void Un_fallo_transitorio_guarda_solo_el_tipo_y_no_alerta_mientras_queden_reintentos()
    {
        var alerta = new AlertaOperativaFalsa();
        using var seguimiento = new SeguimientoReintentosAnalisisIa(alerta);
        var trabajo = CrearTrabajo();

        seguimiento.AlEmpezarIntento(trabajo.Id);
        seguimiento.RegistrarFallo(trabajo, new IOException(TextoPrivado));

        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Pendiente, "todavía no se alcanzó MaximoIntentos");
        trabajo.UltimoError.Should().Be(nameof(IOException));
        alerta.Alertas.Should().BeEmpty();
        alerta.ExcepcionesCapturadas.Should().BeEmpty("un fallo transitorio con reintentos restantes no debe generar un evento de Sentry");
        alerta.ExcepcionesSinMensajeCapturadas.Should().BeEmpty();
    }

    [Fact]
    public void Al_agotar_los_reintentos_emite_una_alerta_con_el_historial_saneado()
    {
        var alerta = new AlertaOperativaFalsa();
        using var seguimiento = new SeguimientoReintentosAnalisisIa(alerta);
        var trabajo = CrearTrabajo();

        for (var intento = 1; intento < TrabajoAnalisisDocumento.MaximoIntentos; intento++)
        {
            seguimiento.AlEmpezarIntento(trabajo.Id);
            seguimiento.RegistrarFallo(trabajo, new IOException(TextoPrivado));
        }

        alerta.ExcepcionesSinMensajeCapturadas.Should().BeEmpty("aún quedaba al menos un reintento");

        seguimiento.AlEmpezarIntento(trabajo.Id);
        var excepcion = new IOException(TextoPrivado, new TimeoutException("Causa privada"));
        seguimiento.RegistrarFallo(trabajo, excepcion);

        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Fallido);
        trabajo.UltimoError.Should().Be(nameof(IOException));
        alerta.ExcepcionesCapturadas.Should().BeEmpty();
        alerta.Alertas.Should().BeEmpty();
        var captura = alerta.ExcepcionesSinMensajeCapturadas.Should().ContainSingle().Which;
        captura.Codigo.Should().Be("DocumentosIa.AnalisisFallido");
        captura.Excepcion.Should().BeSameAs(excepcion);
        var migas = captura.MigasDePan;
        migas.Should().HaveCount(TrabajoAnalisisDocumento.MaximoIntentos);
        for (var intento = 1; intento <= TrabajoAnalisisDocumento.MaximoIntentos; intento++)
            migas[intento - 1].Should().Be($"Intento {intento}/{TrabajoAnalisisDocumento.MaximoIntentos} de VerificacionIa falló para el trabajo {trabajo.Id}: IOException");
    }

    [Theory]
    [InlineData(nameof(FileNotFoundException))]
    [InlineData(nameof(NotSupportedException))]
    [InlineData(nameof(DocumentoSinTextoException))]
    public void Un_fallo_definitivo_alerta_de_inmediato_sin_gastar_reintentos(string tipoExcepcion)
    {
        var alerta = new AlertaOperativaFalsa();
        using var seguimiento = new SeguimientoReintentosAnalisisIa(alerta);
        var trabajo = CrearTrabajo();

        seguimiento.AlEmpezarIntento(trabajo.Id);
        seguimiento.RegistrarFallo(trabajo, tipoExcepcion switch
        {
            nameof(FileNotFoundException) => new FileNotFoundException(TextoPrivado, "ruta-privada"),
            nameof(NotSupportedException) => new NotSupportedException(TextoPrivado),
            _ => new DocumentoSinTextoException(TextoPrivado),
        });

        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Fallido, "no tiene sentido reintentar algo que no puede cambiar de resultado");
        trabajo.Intentos.Should().Be(1, "el salto a Fallido es inmediato, no por agotar MaximoIntentos");
        trabajo.UltimoError.Should().Be(tipoExcepcion);
        alerta.ExcepcionesCapturadas.Should().BeEmpty();
        alerta.Alertas.Should().BeEmpty();
        var captura = alerta.ExcepcionesSinMensajeCapturadas.Should().ContainSingle().Which;
        captura.Codigo.Should().Be("DocumentosIa.AnalisisFallido");
        captura.Excepcion.GetType().Name.Should().Be(tipoExcepcion);
        captura.MigasDePan.Should().ContainSingle().Which
            .Should().EndWith($"{trabajo.Id}: {tipoExcepcion}").And.NotContainAny(TextoPrivado, "ruta-privada");
    }

    /// <summary>No se repite solo, pero pasadas las 24 horas la lectura puede salir bien: una persona tiene que poder pedirla.</summary>
    [Fact]
    public void El_limite_del_Documento_termina_el_analisis_pero_deja_volver_a_pedirlo()
    {
        var alerta = new AlertaOperativaFalsa();
        using var seguimiento = new SeguimientoReintentosAnalisisIa(alerta);
        var trabajo = CrearTrabajo();

        seguimiento.AlEmpezarIntento(trabajo.Id);
        seguimiento.RegistrarFallo(trabajo, new LimiteLecturasDocumentoException("sin lecturas"));

        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Fallido);
        trabajo.Intentos.Should().Be(1);
        SeguimientoReintentosAnalisisIa.FalloDefinitivamente(trabajo).Should().BeFalse();
        alerta.ExcepcionesSinMensajeCapturadas.Should().BeEmpty("es el tope haciendo su trabajo, no una avería");
    }

    [Fact]
    public void Las_migas_de_un_trabajo_no_se_mezclan_con_las_de_otro()
    {
        var alerta = new AlertaOperativaFalsa();
        using var seguimiento = new SeguimientoReintentosAnalisisIa(alerta);
        var trabajoA = CrearTrabajo();
        var trabajoB = CrearTrabajo();

        // Trabajo A: un intento fallido transitorio, sin llegar a agotar — deja una miga y se abandona (p. ej. tuvo éxito en un intento posterior no modelado aquí).
        seguimiento.AlEmpezarIntento(trabajoA.Id);
        seguimiento.RegistrarFallo(trabajoA, new IOException($"Fallo de A para el documento {trabajoA.DocumentoId}."));

        // Trabajo B: distinto Id — debe abrir un ámbito nuevo, no heredar la miga de A.
        for (var intento = 1; intento < TrabajoAnalisisDocumento.MaximoIntentos; intento++)
        {
            seguimiento.AlEmpezarIntento(trabajoB.Id);
            seguimiento.RegistrarFallo(trabajoB, new IOException($"Fallo de B número {intento} para el documento {trabajoB.DocumentoId}."));
        }
        seguimiento.AlEmpezarIntento(trabajoB.Id);
        seguimiento.RegistrarFallo(trabajoB, new IOException($"Fallo de B definitivo para el documento {trabajoB.DocumentoId}."));

        var migasDeB = alerta.ExcepcionesSinMensajeCapturadas.Should().ContainSingle("solo B llegó a agotar sus reintentos").Which.MigasDePan;
        migasDeB.Should().HaveCount(TrabajoAnalisisDocumento.MaximoIntentos);
        migasDeB.Should().OnlyContain(
            miga => miga.Contains(trabajoB.Id.ToString()),
            "el historial adjunto al evento de B no debe contener migas de A");
    }

    [Fact]
    public void Reintentos_consecutivos_del_mismo_trabajo_reutilizan_el_mismo_ambito()
    {
        var alerta = new AlertaOperativaFalsa();
        using var seguimiento = new SeguimientoReintentosAnalisisIa(alerta);
        var trabajo = CrearTrabajo();

        seguimiento.AlEmpezarIntento(trabajo.Id);
        seguimiento.AlEmpezarIntento(trabajo.Id); // mismo Id que la llamada anterior — no debe abrir un ámbito nuevo.
        seguimiento.RegistrarFallo(trabajo, new IOException("Primer fallo."));

        seguimiento.AlEmpezarIntento(trabajo.Id);
        seguimiento.RegistrarFallo(trabajo, new FileNotFoundException("Segundo fallo, ahora definitivo."));

        var captura = alerta.ExcepcionesSinMensajeCapturadas.Should().ContainSingle().Which;
        captura.MigasDePan.Should().ContainSingle(
            miga => miga.EndsWith($"{trabajo.Id}: IOException"),
            "la miga del primer intento debía seguir viva cuando el segundo emitió la alerta");
    }
}
