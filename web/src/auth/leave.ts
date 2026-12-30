/** Leaves the app for another site. In a file of its own because tests can’t replace window.location. */
export function leaveFor(url: string): void {
  window.location.assign(url);
}
