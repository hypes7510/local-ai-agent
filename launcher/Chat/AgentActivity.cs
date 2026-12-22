using System;
using System.Collections.Generic;
using System.Globalization;

namespace LocalAIChat
{
    internal enum AgentActivityPhase { Idle, Starting, Preparing, Replying, Tool, Result, Approval, Saving, Paused, Finished, NeedsAttention, Updating }

    internal sealed class AgentActivity
    {
        private readonly Queue<string> recentResults = new Queue<string>();
        public AgentActivityPhase Phase { get; private set; }
        public string Tool { get; private set; }
        public int Successful { get; private set; }
        public int Unsuccessful { get; private set; }
        public string LastResult { get; private set; }

        public void Reset(AgentActivityPhase phase)
        {
            Phase = phase;
            Tool = null;
            Successful = Unsuccessful = 0;
            recentResults.Clear();
            LastResult = null;
        }

        public bool Change(AgentActivityPhase phase, string tool = null)
        {
            if (phase == Phase && tool == Tool) return false;
            Phase = phase;
            Tool = tool;
            return true;
        }

        public void RecordResult(string tool, bool succeeded)
        {
            if (succeeded) Successful++; else Unsuccessful++;
            if (recentResults.Count == 6) recentResults.Dequeue();
            LastResult = ToolLabel(tool) + (succeeded ? " (success)" : " (error)");
            recentResults.Enqueue(LastResult);
            Change(AgentActivityPhase.Result, tool);
        }

        public string RecentResults() { return String.Join("; ", recentResults); }

        public static string ToolLabel(string name)
        {
            switch (name)
            {
                case "Glob": return "Finding files";
                case "Grep": return "Searching file contents";
                case "mcp__local-ai-handoff__" + LocalNameSearch.Tool: return "Searching this PC by name";
                case "Read": return "Reading a file";
                case "Edit": return "Editing a file";
                case "Write": return "Writing a file";
                case "PowerShell": return "Running a PowerShell command";
                case "mcp__local-ai-handoff__inspect_file_bytes": return "Checking a binary file";
                case "mcp__local-ai-handoff__" + AssistantHandoffMcp.ZipPreviewName: return "Previewing a ZIP file";
                case "mcp__local-ai-handoff__" + ProjectProtectedNotes.ProtectTool: return "Saving an encrypted note";
                case "mcp__local-ai-handoff__" + ProjectProtectedNotes.UnprotectTool: return "Opening an encrypted note";
                case "mcp__local-ai-handoff__map_toolkit": return "Checking a map layout or build status";
                case "mcp__local-ai-handoff__handoff_request_help": return "Preparing a handoff";
                default: return "Using a tool";
            }
        }

        public string[] Lines(int queue, bool includeAlternatives = false)
        {
            string main;
            switch (Phase)
            {
                case AgentActivityPhase.Starting: main = "Starting the task."; break;
                case AgentActivityPhase.Preparing: main = "Preparing the prompt."; break;
                case AgentActivityPhase.Replying: main = "Writing the reply."; break;
                case AgentActivityPhase.Tool: main = ToolLabel(Tool) + "."; break;
                case AgentActivityPhase.Result: main = "A tool returned a result."; break;
                case AgentActivityPhase.Approval: main = "Waiting for your approval."; break;
                case AgentActivityPhase.Saving: main = "Saving task progress."; break;
                case AgentActivityPhase.Paused: main = "The task is paused."; break;
                case AgentActivityPhase.Finished: main = "The reply finished."; break;
                case AgentActivityPhase.NeedsAttention: main = "The task needs attention. Check the chat for details."; break;
                case AgentActivityPhase.Updating: main = "Installing the Local AI update."; break;
                default: main = "Ready for a task."; break;
            }
            var lines = new List<string> { main };
            var facts = new List<string>();
            if (Unsuccessful > 0) facts.Add(Count(Unsuccessful, "tool result", "tool results") + " reported an error.");
            if (Successful > 0) facts.Add(Count(Successful, "tool result", "tool results") + " succeeded.");
            if (queue > 0) facts.Add(Count(queue, "message", "messages") + " queued.");
            if (facts.Count > 0) lines.Add(main + " " + String.Join(" ", facts));
            if (includeAlternatives)
            {
                string alternate = null;
                switch (Phase)
                {
                    case AgentActivityPhase.Starting: alternate = "The agent is starting the task."; break;
                    case AgentActivityPhase.Preparing: alternate = "The main model is processing the prompt."; break;
                    case AgentActivityPhase.Replying: alternate = "The main model is generating a reply."; break;
                    case AgentActivityPhase.Tool: alternate = "Tool in progress: " + ToolLabel(Tool) + "."; break;
                    case AgentActivityPhase.Saving: alternate = "The agent is saving the current task."; break;
                }
                if (alternate != null) lines.Add(facts.Count == 0 ? alternate : alternate + " " + String.Join(" ", facts));
            }
            return lines.ToArray();
        }

        public string Facts(int queue)
        {
            return String.Format(CultureInfo.InvariantCulture, "Successful tool results: {0}. Tool errors: {1}. Queued messages: {2}.", Successful, Unsuccessful, queue);
        }

        private static string Count(int count, string singular, string plural)
        {
            return count.ToString(CultureInfo.InvariantCulture) + " " + (count == 1 ? singular : plural);
        }
    }
}
