/** Shows every argument exactly as it will be sent. Supervisors decide based on this. */
export function Arguments({ values }: { values: Record<string, unknown> }) {
  return (
    <dl>
      {Object.entries(values).map(([name, value]) => (
        <div key={name}><dt>{name}</dt><dd>{typeof value === 'string' ? value : JSON.stringify(value)}</dd></div>
      ))}
    </dl>
  );
}
