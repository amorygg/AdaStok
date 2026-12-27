// Printing needs a script. The button stays hidden without one, and the page says to use the browser's own command.
for (const button of document.querySelectorAll('[data-print]')) {
  button.hidden = false;
  button.addEventListener('click', () => window.print());
}
