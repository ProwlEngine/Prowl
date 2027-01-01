using System;
using System.Collections.Generic;

namespace Prowl.Graphite;

public abstract partial class GraphicsDevice
{
    internal ExecutionTask ExecuteFrame(GraphLayout layout, PassContext context, GraphExecution execution, IProfiler[] profilers)
    {
        ValidationHelpers.RequireNotNull(this, profilers, nameof(profilers), nameof(FrameGraph.Execute));

        FrameGraph graph = execution.Graph;
        ExecutionTask task = BeginExecution(graph.Name, profilers);
        execution.Begin(task);
        try
        {
            try
            {
                try
                {
                    execution.Prepare();
                    execution.Run(layout, context);
                }
                finally
                {
                    execution.RestoreRestingStates("Execution");
                }
            }
            finally
            {
                execution.End();
            }
        }
        catch
        {
            CompleteExecution(task);
            throw;
        }

        CompleteExecution(task);
        PresentTargets(graph);
        return task;
    }

    private void PresentTargets(FrameGraph graph)
    {
        List<Swapchain>? presents = null;
        for (int i = 0; i < graph.ResourceCount; i++)
        {
            FrameResource resource = graph.ResourceAt(i);
            if (!GraphExecution.WroteTarget(resource) || resource.TargetFramebuffer!.OwningSwapchain is not { } swapchain)
                continue;

            presents ??= [];
            if (!presents.Contains(swapchain))
                presents.Add(swapchain);
        }

        if (presents == null)
            return;

        foreach (Swapchain swapchain in presents)
            SwapBuffers(swapchain);
    }
}
