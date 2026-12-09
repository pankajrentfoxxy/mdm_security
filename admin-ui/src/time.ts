// A5: all storage is UTC; display is India Standard Time.
const ist = new Intl.DateTimeFormat('en-IN', {
  timeZone: 'Asia/Kolkata',
  dateStyle: 'medium',
  timeStyle: 'medium',
});

export const formatIst = (iso: string | null | undefined) => (iso ? `${ist.format(new Date(iso))} IST` : '—');
