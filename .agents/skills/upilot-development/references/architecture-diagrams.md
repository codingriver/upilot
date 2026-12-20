# Multidimensional architecture analysis

Use the requested scope and entry point. For existing behavior, check declarations,
signatures and call sites in the current checkout. For a design-only review, use the
proposal as evidence. When combining a design with source, mark the affected files,
types, methods and edges as proposed additions (拟新增) or changes (拟调整).
Mark unresolved paths, signatures and relationships as 待确认.

## Default diagrams

1. **Annotated script tree.** Show the relevant directories and key scripts as a text
   tree using repository-relative paths. Beside each script, list its responsibilities
   and key actions. A longer annotation can go immediately above the file at the same
   indentation.
2. **Class hierarchy.** Use Mermaid `classDiagram` to show inheritance and interface
   implementation. For each base class, list all virtual, abstract and override methods
   it declares, including overloads, plus its other core methods. For each subclass,
   show the key overrides, inherited methods it uses (name the declaring base), and
   its own core methods. Apply both rules to intermediate base classes. Include method
   names, parameter types and return types, and mark overrides explicitly. Prioritize
   entry points, extension points, state changes and lifecycle methods. If a declaration
   is unavailable, state which part of the inventory could be verified.
3. **Static method call graph.** Use Mermaid `flowchart` with arrows from caller to
   callee. Start at the requested method or scenario, or name the main entry you chose.
   Follow the main chain and branches that affect the result. Identify nodes by type
   and method, using parameter types to distinguish overloads and return types where
   they explain a branch. Label significant arguments, conditions and callbacks on the
   edges. Cite the source location for key existing calls. Across the Unity Bridge and
   Python Server, label the protocol message and its handler at the process boundary.

## Additional diagrams

For a whole feature, complete proposal or feature-wide technical document, put a
functional mind map before the default diagrams. Group branches by responsibility.
Honor the requested layout. For source and technical designs, default to a one-sided
left-to-right tree. A two-sided tree with undirected links suits peer responsibilities,
a radial map suits early exploration, and a top-down tree suits subsystem decomposition.
Use a format supported by the destination and identify the actual layout if the
renderer requires a substitution.

| When the reader needs to understand | Diagram to add |
| --- | --- |
| Ordering, callbacks, asynchronous waits, timeout or fallback | Mermaid `sequenceDiagram` for a representative interaction |
| Which states permit progress, cancellation, recovery or retry | Mermaid `stateDiagram-v2` with transition conditions |
| Interface ownership or the impact of a cross-module change | Module dependencies, with arrows from dependent to dependency |
| Decisions and exceptions in a business rule | A flowchart whose nodes name business steps |
| Where data originates, changes, is stored or consumed | A data flow diagram labeling the data and its direction |

Under each additional diagram, explain in one sentence what question it answers.
Respect requests such as “只出基础图谱” or “只画时序图”. Deliver Markdown in chat by
default. When asked to update a document, update its relevant section and revise
existing diagrams in place. Claims about runtime behavior must stay within the
available static evidence.
