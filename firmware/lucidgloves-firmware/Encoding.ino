/*struct inputData {
  int* flexion;
  int joyX;
  int joyY;
  bool joyClick;
  bool triggerButton;
  bool aButton;
  bool bButton;
  bool grab;
  bool pinch;
};

struct outputData{
  int* hapticLimits;
};
*/

#if ENCODING == ENCODING_LEGACY
//legacy encoding
char* encode(int* flexion, int joyX, int joyY, bool joyClick, bool triggerButton, bool aButton, bool bButton, bool grab, bool pinch, bool calib, bool menu){
  static char stringToEncode[COMMAND_BUFFER_SIZE]; //was 75: a full splay packet is ~90 chars, which overflowed it
  
  sprintf(stringToEncode, "%d&%d&%d&%d&%d&%d&%d&%d&%d&%d&%d&%d&%d\n", 
  flexion[0], flexion[1], flexion[2], flexion[3], flexion[4],
  joyX, joyY, joyClick,
  triggerButton, aButton, bButton, grab, pinch
  );
  return stringToEncode;
}
//legacy decoding
void decodeData(char* stringToDecode, int* hapticLimits){
    byte index = 0;
    char* ptr = strtok(stringToDecode, "&");  // takes a list of delimiters
    while(ptr != NULL)
    {
        hapticLimits[index] = atoi(ptr);
        index++;
        ptr = strtok(NULL, "&");  // takes a list of delimiters
    }
}
#endif

#if ENCODING == ENCODE_ALPHA
//alphabetic encoding
char* encode(int* flexion, int joyX, int joyY, bool joyClick, bool triggerButton, bool aButton, bool bButton, bool grab, bool pinch, bool calib, bool menu){
  static char stringToEncode[COMMAND_BUFFER_SIZE]; //was 75: a full splay packet is ~90 chars, which overflowed it
  int trigger = (flexion[1] > ANALOG_MAX/2) ? (flexion[1] - ANALOG_MAX/2) * 2:0;
  #if USING_SPLAY
  sprintf(stringToEncode, "A%dB%dC%dD%dE%dF%dG%dP%d%s%s%s%s%s%s%s%s(AB)%d(BB)%d(CB)%d(DB)%d(EB)%d\n", 
  flexion[0], flexion[1], flexion[2], flexion[3], flexion[4],
  joyX, joyY, trigger, joyClick?"H":"",
  triggerButton?"I":"", aButton?"J":"", bButton?"K":"", grab?"L":"", pinch?"M":"", menu?"N":"", calib?"O":"",
  flexion[5], flexion[6], flexion[7], flexion[8], flexion[9]
  );
  #else
  sprintf(stringToEncode, "A%d,B%d,C%d,D%d,E%d,F%d,G%dP%d%s%s%s%s%s%s%s%s\n", 
  flexion[0], flexion[1], flexion[2], flexion[3], flexion[4],
  joyX, joyY, trigger, joyClick?"H":"",
  triggerButton?"I":"", aButton?"J":"", bButton?"K":"", grab?"L":"", pinch?"M":"", menu?"N":"", calib?"O":""
  );
  #endif
  return stringToEncode;
}

//raw mode: unprocessed sensor readings, the host does mixing/calibration/filtering.
//Per finger (A..E): (xS) sin / primary sensor, (xC) cos / second sensor, (xP) splay sensor,
//(xU) the firmware's unwrapped turn count in hundredths of a turn (host uses it to pick the right turn).
//Gesture-derived buttons are left out (they need processed positions); the host derives those.
char* encodeRaw(int* sinRaw, int* cosRaw, int* splayRaw, int* centiTurns, int joyX, int joyY, bool joyClick, bool triggerButton, bool aButton, bool bButton, bool grab, bool pinch, bool calib, bool menu){
  static char rawString[COMMAND_BUFFER_SIZE];
  const char fingers[] = "ABCDE";
  int length = 0;
  for (int i = 0; i < NUM_FINGERS; i++){
    length += snprintf(rawString + length, COMMAND_BUFFER_SIZE - length, "(%cS)%d(%cC)%d(%cP)%d(%cU)%d", fingers[i], sinRaw[i], fingers[i], cosRaw[i], fingers[i], splayRaw[i], fingers[i], centiTurns[i]);
  }
  snprintf(rawString + length, COMMAND_BUFFER_SIZE - length, "F%dG%d%s%s%s%s%s%s%s%s\n",
    joyX, joyY, joyClick?"H":"",
    (!TRIGGER_GESTURE && triggerButton)?"I":"", aButton?"J":"", bButton?"K":"",
    (!GRAB_GESTURE && grab)?"L":"", (!PINCH_GESTURE && pinch)?"M":"", menu?"N":"", calib?"O":"");
  return rawString;
}

//alpha decoding
void decodeData(char* stringToDecode, int* hapticLimits){

  //Z commands are handled in commands.ino before this is called
  hapticLimits[0] = getArgument(stringToDecode, 'A'); //thumb
  hapticLimits[1] = getArgument(stringToDecode, 'B'); //index
  hapticLimits[2] = getArgument(stringToDecode, 'C'); //middle
  hapticLimits[3] = getArgument(stringToDecode, 'D'); //ring
  hapticLimits[4] = getArgument(stringToDecode, 'E'); //pinky
}

int getArgument(char* stringToDecode, char command){
  char* start = strchr(stringToDecode, command);
  if (start == NULL)
    return -1;
  else
    return atoi(start + 1);
}

#endif
