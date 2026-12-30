using System.Reflection;
using System.Text.Json.Serialization;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Architecture.Tests.Soporte;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using MediatR;

namespace CaeManager.Architecture.Tests;

public class NumeroVistoValidacionInboundTests
{
    [Fact]
    public void Toda_validacion_documental_recibe_el_numero_visto_y_llama_al_cotejo_comun()
    {
        var aplicacion = typeof(ValidarEvidenciaInboundCommand).Assembly;
        var grafo = new GrafoDeLlamadasIl([aplicacion]);
        // Partir de las escrituras del dominio permite detectar comandos con otro nombre.
        // Aplicar un veredicto previo delegando en otro handler no es una nueva validación.
        MethodInfo[] escrituras =
        [
            typeof(EvidenciaInbound).GetMethod(nameof(EvidenciaInbound.Registrar))!,
            typeof(EvidenciaInbound).GetMethod(nameof(EvidenciaInbound.Validar))!,
            typeof(EvidenciaInbound).GetMethod(nameof(EvidenciaInbound.RevalidarIdentidad))!,
            typeof(VeredictoInbound).GetMethod(nameof(VeredictoInbound.Validar))!,
            typeof(RevalidacionRequisitoInbound).GetMethod(nameof(RevalidacionRequisitoInbound.Decidir))!,
            typeof(RevalidacionRequisitoInbound).GetMethod(nameof(RevalidacionRequisitoInbound.Materializar))!
        ];
        var validadores = escrituras.SelectMany(m => grafo.QueReferencian(m)).Select(Exterior).ToHashSet();
        validadores.Should().Contain([typeof(ValidarEvidenciaInboundCommandHandler), typeof(RegistrarEvidenciaInboundCommandHandler),
            typeof(RegistrarVeredictoInboundCommandHandler), typeof(DecidirRevalidacionInboundCommandHandler)]);

        var cotejo = typeof(ISerializacionFechasDocumentoOriginal)
            .GetMethod(nameof(ISerializacionFechasDocumentoOriginal.CotejarNumeroVistoAsync))!;
        var cotejan = grafo.QueAlcanzan([cotejo]);
        var comandos = new HashSet<Type>();
        var revisados = new HashSet<Type>();
        foreach (var tipo in aplicacion.GetTypes().Where(t => t.IsClass && !t.IsAbstract))
        {
            foreach (var interfaz in tipo.GetInterfaces().Where(i => i.IsGenericType
                && i.GetGenericTypeDefinition() == typeof(IRequestHandler<,>)))
            {
                var comando = interfaz.GetGenericArguments()[0];
                if (!validadores.Contains(tipo) && !EsValidacionDocumental(comando)) continue;

                revisados.Add(tipo);
                comandos.Add(comando);
                var propiedad = comando.GetProperty(nameof(ValidarEvidenciaInboundCommand.IdentidadVista));
                propiedad.Should().NotBeNull($"{comando.Name} debe recibir el número visto");
                propiedad!.PropertyType.Should().Be(typeof(NumeroIdentidadVisto));
                (propiedad.GetCustomAttribute<JsonIgnoreAttribute>()?.Condition).Should().Be(JsonIgnoreCondition.Always);
                var handle = tipo.GetInterfaceMap(interfaz).TargetMethods.Single();
                cotejan.Should().Contain(ClaveMetodo.De(handle), $"{tipo.Name} debe cotejar bajo bloqueo");
                grafo.QueAlcanzan([propiedad.GetMethod!]).Should().Contain(ClaveMetodo.De(handle),
                    $"{tipo.Name} debe leer el número que llegó en el comando");
            }
        }
        validadores.Except(revisados).Should().BeEmpty("toda escritura debe quedar vinculada a un comando comprobado");
        comandos.Should().Contain(aplicacion.GetTypes().Where(EsValidacionDocumental));
    }

    private static bool EsValidacionDocumental(Type tipo) =>
        typeof(ICommandBase).IsAssignableFrom(tipo)
        && tipo.Namespace?.StartsWith(typeof(ValidarEvidenciaInboundCommand).Namespace!, StringComparison.Ordinal) == true
        && (tipo.Name.Contains("Validar", StringComparison.OrdinalIgnoreCase)
            || tipo.Name.Contains("Validacion", StringComparison.OrdinalIgnoreCase)
            || tipo.Name.StartsWith("Aprobar", StringComparison.Ordinal)
            || tipo.Name.StartsWith("Aceptar", StringComparison.Ordinal)
            || tipo.Name.StartsWith("Confirmar", StringComparison.Ordinal)
            || tipo.Name.StartsWith("Registrar", StringComparison.Ordinal));

    private static Type Exterior(MethodBase metodo)
    {
        var tipo = metodo.DeclaringType!;
        while (tipo.DeclaringType is { } exterior) tipo = exterior;
        return tipo;
    }
}
